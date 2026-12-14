using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Pagedraft.Api.Data;
using Pagedraft.Api.Models;
using Pagedraft.Api.Services;
using Pagedraft.Api.Services.Ai;
using Pagedraft.Api.Services.Ai.Contracts;
using Pagedraft.Api.Services.Analysis;
using Pagedraft.Api.Services.Analysis.Hebrew;
using Xunit;

namespace Pagedraft.Api.Tests;

/// <summary>
/// Loads the shipped <c>Ai:AnalysisRepair</c> block straight out of the API project's appsettings files, so a
/// test asserts against the config that ships rather than a hand-authored options object.
/// </summary>
internal static class ShippedAnalysisRepairConfig
{
    public const string BaseFile = "appsettings.json";
    public const string ProductionFile = "appsettings.Production.json";

    /// <summary>The bound <c>Ai:AnalysisRepair</c> block from the named appsettings file.</summary>
    public static AnalysisRepairOptions Load(string fileName = BaseFile)
    {
        var path = FindUpward(Path.Combine("Pagedraft.Api", fileName));
        var config = new ConfigurationBuilder().AddJsonFile(path).Build();
        var ai = config.GetSection("Ai").Get<AiOptions>()
            ?? throw new InvalidOperationException($"Could not bind the Ai section of {path}.");
        return ai.AnalysisRepair
            ?? throw new InvalidOperationException($"{fileName} has no Ai:AnalysisRepair block ({path}).");
    }

    /// <summary>The raw <c>PerType</c> map from the named appsettings file (null when the key is absent).</summary>
    public static Dictionary<string, bool>? LoadPerType(string fileName)
    {
        var path = FindUpward(Path.Combine("Pagedraft.Api", fileName));
        return new ConfigurationBuilder().AddJsonFile(path).Build()
            .GetSection("Ai:AnalysisRepair:PerType").Get<Dictionary<string, bool>>();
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
/// Pins the unrepaired analysis types (<c>Custom</c>, <c>Proofread</c>) as unrepaired at every surface that
/// would have to change to enable one, so a "just two config keys" edit turns red with the reason. Enabling a
/// type needs a change at each surface, so each is pinned on its own:
///   (1) the allowlist: the shipped PerType map in both config files, and the gate predicate it drives;
///   (2) the dispatch switches: GlossaryRepairPass.Apply and DynamicTermRepairService.ApplyAsync, for both
///       types, under the shipped config;
///   (3) the producer seam: UnifiedAnalysisService.RunAsync, for Custom.
/// Each byte-identity assertion is paired with a Summarization control, so "unchanged" cannot pass
/// vacuously. Synopsis is repaired and asserted open here, except in AnalysisRepairService.RepairAnalysisAsync
/// (reached only when GuardOnly=false), where it is pinned closed. Decisions and measurements:
/// docs/ANALYSIS_OUTPUT_REPAIR.md section 4.1.
/// </summary>
public class AnalysisRepairExclusionRegressionTests
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    /// <summary>Hebrew prose carrying "(Action)", a closed-glossary term (LiteraryTermGlossary.Terms["action"]
    /// = "פעולה"). The glossary stage rewrites it with no model calls, so a byte-identity assertion over this
    /// text fails the moment a dispatch arm exists.</summary>
    private const string HebrewProseWithGlossaryLeak = "התקציר מתאר (Action) מרכזית בעלילת הספר.";

    /// <summary>Hebrew prose opening with a Latin proper noun. Title-Case but value-initial, so
    /// ForeignRunClassifier rule 7 does not spare it (sentence-initial capitalization is orthography, not a
    /// name signal) and rule (7b) does not claim the value start, since a short value can open with a
    /// capitalized leak. With no entity set the dynamic stage classifies it REPAIR, exactly one term-repair
    /// model call: the non-vacuity control for the paragraph-head pin below. The Daniel/דניאל pair is one the
    /// service's validation accepts.</summary>
    private const string HebrewProseWithSentenceInitialLatinName = "Daniel נכנס אל החדר האפל ומצא את המכתב.";

    /// <summary>Why each type stays unrepaired. A failing assertion prints this string, so it carries the
    /// decision rather than "expected true".</summary>
    private static readonly IReadOnlyDictionary<string, string> ExclusionReasons = new Dictionary<string, string>
    {
        [nameof(AnalysisType.Custom)] =
            "d1 EXCLUDED Custom on 2026-07-28 (reasoning NARROWED by c1, same date): its instruction is " +
            "user-authored, so its output is legitimately English / bilingual / quoted / tabular - which " +
            "falsifies the repair layer's \"foreign script = model leakage\" premise - and the layer makes one " +
            "sequential model call per foreign WORD with no cap, so an English answer would be both silently " +
            "mistranslated and a several-hundred-call GPU wedge on a single-GPU host. c1 then MEASURED the " +
            "real Custom corpus and the BENEFIT side is empty too: n=16 rows / 6 distinct instructions / 1 " +
            "user / 2 books, Hebrew script fraction 1.0000 on EVERY row, max offline REPAIR-classified run " +
            "count 0, rows with at least one repair run 0/16 (Wilson 95% CI 0.0-19.4%) - an enabled Custom " +
            "repair would clean NOTHING on that data. See the plan's `## d1 decision` and `## c1 findings`.",
        [nameof(AnalysisType.Proofread)] =
            "Proofread is NEVER repaired, by design and documented (docs/ANALYSIS_OUTPUT_REPAIR.md section 4): " +
            "its output quotes verbatim manuscript spans, so repairing them would corrupt the suggestion diff."
    };

    /// <summary>The unrepaired types: (typeName, reason).</summary>
    public static IEnumerable<object[]> UnrepairedTypes()
    {
        foreach (var pair in ExclusionReasons) yield return new object[] { pair.Key, pair.Value };
    }

    /// <summary>The same set, once per shipped config file: (fileName, typeName, reason).</summary>
    public static IEnumerable<object[]> UnrepairedTypesInBothFiles()
    {
        foreach (var file in new[] { ShippedAnalysisRepairConfig.BaseFile, ShippedAnalysisRepairConfig.ProductionFile })
        {
            foreach (var pair in ExclusionReasons) yield return new object[] { file, pair.Key, pair.Value };
        }
    }

    /// <summary>
    /// The shipped <c>PerType</c> map, in both files, does not enable these types. "Not enabled" accepts
    /// absent or present-and-false (<c>"Custom": false</c> ships explicitly), which
    /// AnalysisRepairGate.Evaluate treats identically.
    /// </summary>
    [Theory]
    [MemberData(nameof(UnrepairedTypesInBothFiles))]
    public void ShippedPerTypeMap_DoesNotEnable(string fileName, string typeName, string reason)
    {
        var perType = ShippedAnalysisRepairConfig.LoadPerType(fileName);
        Assert.True(perType is { Count: > 0 }, $"{fileName} has no Ai:AnalysisRepair:PerType map.");

        var enabled = perType!.TryGetValue(typeName, out var value) && value;
        Assert.False(enabled,
            $"{fileName} now ships Ai:AnalysisRepair:PerType:{typeName} = true, but {typeName} is a " +
            $"DELIBERATE exclusion. {reason}");
    }

    /// <summary>
    /// The allowlist, restated at the predicate the gate call sites consult
    /// (<see cref="AnalysisRepairGate.Evaluate"/>). This goes red on a config-only enable: a key without a
    /// dispatch arm changes no behaviour, so the seam tests below would stay green while the config claimed
    /// coverage it cannot deliver (the dead config docs/ANALYSIS_OUTPUT_REPAIR.md section 4 warns about).
    /// </summary>
    [Theory]
    [MemberData(nameof(UnrepairedTypes))]
    public void ShippedGate_IsClosedFor(string typeName, string reason)
    {
        var shipped = ShippedAnalysisRepairConfig.Load();

        Assert.True(shipped.Enabled, "The shipped repair layer is disabled outright; this test is vacuous.");
        Assert.Equal(AnalysisRepairGateReason.Allowed,
            AnalysisRepairGate.Evaluate(shipped, nameof(AnalysisType.Summarization))); // control: the gate opens for a repaired type

        Assert.True(AnalysisRepairGate.Evaluate(shipped, typeName) == AnalysisRepairGateReason.PerTypeExcluded,
            $"The shipped repair gate is now OPEN for {typeName}. {reason}");
    }

    /// <summary>
    /// The glossary stage has no dispatch arm for these types: <c>GlossaryRepairPass.Apply</c> falls to its
    /// <c>_ =&gt;</c> NoOp and returns the inputs byte-identical, even with a leak the closed glossary would
    /// rewrite. The Summarization control on the same text proves the fixture is repairable.
    /// </summary>
    [Theory]
    [MemberData(nameof(UnrepairedTypes))]
    public void GlossaryDispatch_HasNoArmFor(string typeName, string reason)
    {
        var type = Enum.Parse<AnalysisType>(typeName);

        var control = GlossaryRepairPass.Apply(
            AnalysisType.Summarization, null, HebrewProseWithGlossaryLeak, "he", JsonOpts);
        Assert.True(control.FieldsChanged > 0, // the fixture IS repairable at this seam
            "Summarization control did not repair the fixture, so the byte-identity assertions below would " +
            "pass vacuously. Fix the fixture before trusting this test.");
        Assert.Contains("(פעולה)", control.CleanContent);

        var actual = GlossaryRepairPass.Apply(type, null, HebrewProseWithGlossaryLeak, "he", JsonOpts);

        Assert.True(actual.FieldsChanged == 0 &&
            string.Equals(HebrewProseWithGlossaryLeak, actual.CleanContent, StringComparison.Ordinal),
            $"GlossaryRepairPass.Apply now has a dispatch arm for {type} (it rewrote the value). {reason}");
    }

    /// <summary>
    /// The dynamic span-scoped stage has no dispatch arm for these types: <c>DynamicTermRepairService.ApplyAsync</c>
    /// falls to its <c>_ =&gt;</c> arm, returns the inputs byte-identical and makes no term-repair model call.
    /// The Summarization control makes exactly one on the same text, so the zero is a property of the missing
    /// arm. The two deterministic switches mirror each other and the shipped Mode=GlossaryThenDynamic runs
    /// both stages, so adding one arm alone would ship half the layer.
    /// </summary>
    [Theory]
    [MemberData(nameof(UnrepairedTypes))]
    public async Task DynamicDispatch_HasNoArmFor(string typeName, string reason)
    {
        var type = Enum.Parse<AnalysisType>(typeName);

        var controlRouter = TermRepairRouter();
        var control = await NewDynamicTermRepair(controlRouter).ApplyAsync(
            AnalysisType.Summarization, null, HebrewProseWithSentenceInitialLatinName, "he", JsonOpts,
            bookEntities: null, CancellationToken.None);
        Assert.True(control.fieldsChanged > 0, // the fixture IS repairable at this seam
            "Summarization control did not repair the fixture, so the byte-identity assertions below would " +
            "pass vacuously. Fix the fixture before trusting this test.");
        controlRouter.Verify(r => r.CompleteAsync(It.IsAny<AiRequest>(), It.IsAny<CancellationToken>()), Times.Once);

        var router = TermRepairRouter();
        var actual = await NewDynamicTermRepair(router).ApplyAsync(
            type, null, HebrewProseWithSentenceInitialLatinName, "he", JsonOpts,
            bookEntities: null, CancellationToken.None);

        Assert.True(actual.fieldsChanged == 0 &&
            string.Equals(HebrewProseWithSentenceInitialLatinName, actual.cleanContent, StringComparison.Ordinal),
            $"DynamicTermRepairService.ApplyAsync now has a dispatch arm for {type} (it rewrote the value). {reason}");
        router.Verify(
            r => r.CompleteAsync(It.IsAny<AiRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // Synopsis is repaired: the same surfaces are asserted open, so a silent un-wiring turns them red.

    /// <summary>Synopsis-shaped Hebrew prose whose second paragraph opens with a Latin proper noun, the shape
    /// of the measured false positive (`Chekhov` at a paragraph head, transliterated by the repair model).
    /// Rule (7b) classifies that position LEAVE, so this value comes back byte-identical with no model calls
    /// even though Synopsis is wired. Pinned at the dispatch seam, not only in the classifier's tests.</summary>
    private const string SynopsisProseWithParagraphHeadName =
        "התקציר פותח בתיאור הרקע ההיסטורי של היצירה ובמצבה של הגיבורה.\n\n" +
        "Chekhov הוא ההשוואה המתבקשת לסגנון הסיפור ולקצב שלו.";

    /// <summary>
    /// The allowlist and both deterministic dispatch switches, asserted open for Synopsis: the
    /// <c>PerType</c> map enables it in both files, <see cref="AnalysisRepairGate.Evaluate"/> returns
    /// <c>Allowed</c>, and both switches carry the plain-text arm (the shipped <c>Mode=GlossaryThenDynamic</c>
    /// runs both stages, so one arm alone would ship half the layer). The third switch is a named exclusion,
    /// pinned by <see cref="ShippedSynopsis_IsDeliberatelyOutsideTheValueScopedLlmStage"/>. The glossary half
    /// asserts the leak was rewritten and the dynamic half asserts exactly one router call, so a missing arm
    /// cannot look like a clean value.
    /// </summary>
    [Fact]
    public async Task ShippedSynopsisCoverage_IsWiredAtEveryDeterministicEnablingSurface()
    {
        const string why =
            "Synopsis was ENABLED by f2 on 2026-07-28 after q2 cleared the shipped bar " +
            "(docs/ANALYSIS_OUTPUT_REPAIR.md section 18.2: preservation >= 90% AND over-rewrite exactly 0) on " +
            "q1's OWN fixtures: preservation 100% (6/6), false positives 0, over-rewrite 0, cleaning 100% " +
            "(3/3), LOCAL Ollama | gemma4:12b and cloud gemma-4-31b-it identical, with ZERO recall cost on the " +
            "shipped eight (d5 10/10 with model calls held at exactly 10, d6 21/21). That SUPERSEDES q1's 83% " +
            "/ 1-FP HALT. If you are intentionally rolling Synopsis back, flip the PerType key to false in " +
            "BOTH appsettings files and update this test plus " +
            "AnalysisRepairConfigParityTests.DecisionFor - do not leave a half-wired type. See the plan's " +
            "`## q2 quality-gate results` and `## f2 outcome`.";

        // (1a) The shipped allowlist, in both files.
        foreach (var file in new[] { ShippedAnalysisRepairConfig.BaseFile, ShippedAnalysisRepairConfig.ProductionFile })
        {
            var perType = ShippedAnalysisRepairConfig.LoadPerType(file);
            Assert.True(perType is { Count: > 0 }, $"{file} has no Ai:AnalysisRepair:PerType map.");
            Assert.True(perType!.TryGetValue(nameof(AnalysisType.Synopsis), out var value) && value,
                $"{file} no longer ships Ai:AnalysisRepair:PerType:Synopsis = true. {why}");
        }

        // (1b) The predicate the gate call sites consult.
        var shipped = ShippedAnalysisRepairConfig.Load();
        Assert.True(shipped.Enabled, "The shipped repair layer is disabled outright; this test is vacuous.");
        Assert.True(
            AnalysisRepairGate.Evaluate(shipped, nameof(AnalysisType.Synopsis)) == AnalysisRepairGateReason.Allowed,
            $"The shipped repair gate is CLOSED for Synopsis. {why}");

        // (2a) The glossary dispatch arm: the closed-glossary leak is deterministically rewritten.
        var glossary = GlossaryRepairPass.Apply(
            AnalysisType.Synopsis, null, HebrewProseWithGlossaryLeak, "he", JsonOpts);
        Assert.True(glossary.FieldsChanged > 0 && glossary.CleanContent.Contains("(פעולה)"),
            $"GlossaryRepairPass.Apply no longer has a dispatch arm for Synopsis. {why}");

        // (2b) The dynamic dispatch arm: a value-initial Latin name is a REPAIR run (rule (7b) does not claim
        //      the value start), so the arm makes exactly one term-repair model call.
        var router = TermRepairRouter();
        var dynamic = await NewDynamicTermRepair(router).ApplyAsync(
            AnalysisType.Synopsis, null, HebrewProseWithSentenceInitialLatinName, "he", JsonOpts,
            bookEntities: null, CancellationToken.None);
        Assert.True(dynamic.fieldsChanged > 0 &&
            !string.Equals(HebrewProseWithSentenceInitialLatinName, dynamic.cleanContent, StringComparison.Ordinal),
            $"DynamicTermRepairService.ApplyAsync no longer has a dispatch arm for Synopsis. {why}");
        router.Verify(r => r.CompleteAsync(It.IsAny<AiRequest>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>
    /// Why Synopsis can ship, pinned at the dispatch seam: rule (7b) gates the paragraph-head proper noun
    /// deterministically, so it never reaches the repair model. Synopsis's preservation is a property of the
    /// gate, not of the model; a change that reopens rule (7b) turns this red before a false positive reaches
    /// a user. The value-initial control proves the arm is live and calls the model when the classifier says
    /// REPAIR.
    /// </summary>
    [Fact]
    public async Task ShippedSynopsis_ParagraphHeadProperNoun_NeverReachesTheRepairModel()
    {
        var router = TermRepairRouter();
        var result = await NewDynamicTermRepair(router).ApplyAsync(
            AnalysisType.Synopsis, null, SynopsisProseWithParagraphHeadName, "he", JsonOpts,
            bookEntities: null, CancellationToken.None);

        Assert.True(result.fieldsChanged == 0 &&
            string.Equals(SynopsisProseWithParagraphHeadName, result.cleanContent, StringComparison.Ordinal),
            "A Latin proper noun at a PARAGRAPH HEAD inside a Synopsis value was rewritten. That is q1's " +
            "measured false positive (\"Chekhov\" -> \"צ'כוב\") returning: ForeignRunClassifier rule (7b) is " +
            "what makes this position a deterministic LEAVE, and it is the entire reason Synopsis cleared the " +
            "preservation bar in q2 (100% (6/6) with 0 of 6 values reaching the model). If rule (7b) is being " +
            "removed or narrowed, re-run the d6 preservation gate for Synopsis before shipping it.\n" +
            $"  expected: {SynopsisProseWithParagraphHeadName}\n  actual:   {result.cleanContent}");
        router.Verify(
            r => r.CompleteAsync(It.IsAny<AiRequest>(), It.IsAny<CancellationToken>()), Times.Never);

        // Non-vacuity: same arm and router at a position rule (7b) does not claim (value-initial), where the
        // model is called. So the Times.Never above is a property of (7b), not of a dead arm.
        var control = TermRepairRouter();
        var reached = await NewDynamicTermRepair(control).ApplyAsync(
            AnalysisType.Synopsis, null, HebrewProseWithSentenceInitialLatinName, "he", JsonOpts,
            bookEntities: null, CancellationToken.None);
        Assert.True(reached.fieldsChanged > 0,
            "The value-initial control did not repair, so the paragraph-head assertion above would pass " +
            "vacuously (a dead dispatch arm looks identical to a deterministic LEAVE).");
        control.Verify(r => r.CompleteAsync(It.IsAny<AiRequest>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>Hebrew prose carrying a non-glossary, non-proper-noun English leak ("confusion", a real leak,
    /// docs section 11). Outside `LiteraryTermGlossary.Terms`, so it isolates the value-scoped LLM stage: the
    /// glossary cannot touch it, and `LatinInHebrewContentDetector.HasNonAllowlistedLatin`, the guard
    /// `AnalysisRepairService.RepairPlainTextAsync` consults before calling the model, flags it.</summary>
    private const string HebrewProseWithNonGlossaryLeak = "התקציר מתאר confusion מרכזי בעלילת הספר.";

    /// <summary>The repaired form the scripted router returns. Passes every `IsAcceptableRepair` guard
    /// (non-empty, predominantly Hebrew, no new Latin run, length ratio ~0.90 inside [0.6, 1.6]), so an
    /// existing arm changes the value rather than failing validation and looking like a no-op.</summary>
    private const string HebrewProseRepaired = "התקציר מתאר בלבול מרכזי בעלילת הספר.";

    /// <summary>
    /// Synopsis is deliberately not an arm of the third dispatch switch,
    /// <c>AnalysisRepairService.RepairAnalysisAsync</c>: the value-scoped LLM stage
    /// <c>UnifiedAnalysisService.ApplyAnalysisRepairAsync</c> invokes when <c>GuardOnly=false</c>. Synopsis is
    /// safe only because ForeignRunClassifier rule (7b) makes a paragraph-head proper noun a deterministic
    /// LEAVE, and only DynamicTermRepairService consults the classifier. This stage hands the whole value to
    /// the model, and its validator does not catch a transliteration, which removes a Latin run and barely
    /// moves the length. The reversal condition sits at that switch's <c>default:</c> arm; the measurements
    /// are in docs/ANALYSIS_OUTPUT_REPAIR.md section 4.1.
    /// </summary>
    [Fact]
    public async Task ShippedSynopsis_IsDeliberatelyOutsideTheValueScopedLlmStage()
    {
        const string why =
            "Synopsis is DELIBERATELY not a dispatch arm in AnalysisRepairService.RepairAnalysisAsync " +
            "(be-c01, 2026-07-28) - the value-scoped LLM stage that runs under GuardOnly=false. That stage " +
            "has no ForeignRunClassifier rule-(7b) gate, and rule (7b) is the entire reason Synopsis cleared " +
            "the section-18.2 bar in q2 (0 of 6 legitimate values reach a model). The only measurement of a " +
            "repair model rewriting Synopsis prose is q1's 83% preservation / 1 false positive HALT. If you " +
            "are intentionally adding the arm, re-run the section-18.2 gate for Synopsis THROUGH THIS " +
            "SERVICE first, and update AnalysisRepairConfigParityTests.DispatchCoverageFor. See that " +
            "switch's `default:` arm and docs/ANALYSIS_OUTPUT_REPAIR.md sections 4.1 / 4.2.";

        // (0) The shipped allowlist opens the gate for Synopsis, so with GuardOnly=false
        //     ApplyAnalysisRepairAsync reaches RepairAnalysisAsync for it: the exclusion covers a reachable path.
        var shipped = ShippedAnalysisRepairConfig.Load();
        Assert.True(shipped.Enabled, "The shipped repair layer is disabled outright; this test is vacuous.");
        Assert.True(
            AnalysisRepairGate.Evaluate(shipped, nameof(AnalysisType.Synopsis)) == AnalysisRepairGateReason.Allowed,
            "The shipped repair gate is CLOSED for Synopsis, so this exclusion pin no longer covers a " +
            "reachable path. Re-check f2 before trusting it.");

        // (1) Control first, so a failure says whether the stage was live: Summarization, same fixture and
        //     router, is repaired with exactly one model call.
        var controlRouter = ValueScopedRepairRouter();
        var control = await NewAnalysisRepair(controlRouter).RepairAnalysisAsync(
            AnalysisType.Summarization, structuredJson: null, HebrewProseWithNonGlossaryLeak, "he", JsonOpts,
            CancellationToken.None);
        Assert.True(control.LlmRepaired == 1 && string.Equals(HebrewProseRepaired, control.CleanContent, StringComparison.Ordinal),
            "The Summarization control did not repair the fixture, so the byte-identity assertion below would " +
            "pass vacuously. Fix the fixture (or the scripted reply) before trusting this test.\n" +
            $"  expected: {HebrewProseRepaired}\n  actual:   {control.CleanContent}");
        controlRouter.Verify(r => r.CompleteAsync(It.IsAny<AiRequest>(), It.IsAny<CancellationToken>()), Times.Once);

        // (2) Synopsis falls to the `default:` arm: byte-identical value, all counters 0, no model calls.
        var router = ValueScopedRepairRouter();
        var actual = await NewAnalysisRepair(router).RepairAnalysisAsync(
            AnalysisType.Synopsis, structuredJson: null, HebrewProseWithNonGlossaryLeak, "he", JsonOpts,
            CancellationToken.None);

        Assert.True(string.Equals(HebrewProseWithNonGlossaryLeak, actual.CleanContent, StringComparison.Ordinal),
            $"AnalysisRepairService.RepairAnalysisAsync now REPAIRS a Synopsis value. {why}\n" +
            $"  expected: {HebrewProseWithNonGlossaryLeak}\n  actual:   {actual.CleanContent}");
        Assert.True(actual.LlmFlagged == 0 && actual.LlmRepaired == 0 && actual.LlmFailSafe == 0,
            $"AnalysisRepairService.RepairAnalysisAsync now has a dispatch arm for Synopsis (it flagged " +
            $"{actual.LlmFlagged} / repaired {actual.LlmRepaired} / fail-safed {actual.LlmFailSafe} " +
            $"field(s)). {why}");
        router.Verify(r => r.CompleteAsync(It.IsAny<AiRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>A router scripted for the value-scoped stage: it returns a whole repaired Hebrew value (not a
    /// span-repair JSON envelope), which is what <see cref="AnalysisRepairService"/> expects.</summary>
    private static Mock<IAiRouter> ValueScopedRepairRouter()
    {
        var mock = new Mock<IAiRouter>();
        mock.Setup(r => r.CompleteAsync(It.IsAny<AiRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiResponse { Content = HebrewProseRepaired, Provider = "test", Model = "test" });
        return mock;
    }

    private static AnalysisRepairService NewAnalysisRepair(Mock<IAiRouter> router)
        => new(router.Object, NullLogger<AnalysisRepairService>.Instance);

    /// <summary>A term-repair router whose reply passes DynamicTermRepairService's replacement validation
    /// (native script, one word, inside the length cap), so an existing dispatch arm changes the value rather
    /// than failing validation and looking like a no-op.</summary>
    private static Mock<IAiRouter> TermRepairRouter()
    {
        var mock = new Mock<IAiRouter>();
        mock.Setup(r => r.CompleteAsync(It.IsAny<AiRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiResponse { Content = "{\"replacement\":\"דניאל\"}", Provider = "test", Model = "test" });
        return mock;
    }

    private static DynamicTermRepairService NewDynamicTermRepair(Mock<IAiRouter> router)
        => new(router.Object, NullLogger<DynamicTermRepairService>.Instance);

    /// <summary>
    /// Custom's real path: the editor type picker and the async-job path both land on
    /// <c>UnifiedAnalysisService.RunAsync</c> with the user's prompt as the instruction. Under the shipped
    /// config loaded from appsettings.json, the persisted <c>ResultText</c> is byte-identical to what the
    /// model returned. The Summarization control (same service, model output and book) is rewritten, so a
    /// green means "the layer ran and skipped Custom", never "the layer was off". <c>StructuredResult</c> is
    /// null for Custom (TryParseStructured's <c>_ =&gt; null</c> arm), so enabling it would make the whole
    /// ResultText repairable prose with no field whitelist.
    /// </summary>
    [Fact]
    public async Task RunAsync_Custom_UnderTheShippedConfig_LeavesResultTextByteIdentical()
    {
        const string modelOutput = "התשובה מתארת (Action) מרכזית בעלילה.";

        await using var db = NewDb();
        var svc = NewUnifiedAnalysisService(db, modelOutput, out var chapterId);

        var custom = await svc.RunAsync(
            AnalysisScope.Chapter, AnalysisType.Custom, chapterId,
            customPrompt: "סכם את הפרק במשפט אחד.", language: "he", jobId: null, ct: CancellationToken.None);

        // Control first, so a failure tells you whether the layer was live.
        var control = await svc.RunAsync(
            AnalysisScope.Chapter, AnalysisType.Summarization, chapterId,
            customPrompt: null, language: "he", jobId: null, ct: CancellationToken.None);
        Assert.Contains("(פעולה)", control.ResultText);
        Assert.DoesNotContain("Action", control.ResultText);

        Assert.True(string.Equals(modelOutput, custom.ResultText, StringComparison.Ordinal),
            "A Custom analysis result is now being REPAIRED on the RunAsync seam. Expected the model's text " +
            $"back byte-identical.\n  expected: {modelOutput}\n  actual:   {custom.ResultText}\n" +
            "d1 EXCLUDED Custom on 2026-07-28: its instruction is user-authored, so its output is legitimately " +
            "English / bilingual / quoted / tabular — which falsifies the repair layer's 'foreign script = " +
            "model leakage' premise — and the layer makes one sequential model call per foreign WORD with no " +
            "cap, so an English answer would be both mistranslated and a several-hundred-call GPU wedge.");

        // Why the blast radius would be the whole text: Custom has no structured payload to whitelist.
        Assert.Null(custom.StructuredResult);
    }

    private static AppDbContext NewDb()
        => new(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);

    /// <summary>A directly constructed <see cref="UnifiedAnalysisService"/> wired to the shipped
    /// Ai:AnalysisRepair block.</summary>
    private static UnifiedAnalysisService NewUnifiedAnalysisService(
        AppDbContext db, string modelOutput, out Guid chapterId)
    {
        var router = new Mock<IAiRouter>();
        router.Setup(r => r.CompleteAsync(It.IsAny<AiRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiResponse { Content = modelOutput, Provider = "test", Model = "gemma4:12b" });

        var bookId = Guid.NewGuid();
        chapterId = Guid.NewGuid();
        var chapter = chapterId;
        var context = new Mock<IAnalysisContextService>();
        context.Setup(c => c.BuildContextAsync(
                It.IsAny<AnalysisScope>(), It.IsAny<Guid>(), It.IsAny<AnalysisType>(),
                It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((AnalysisScope scope, Guid _, AnalysisType type, string _, CancellationToken _) =>
                new AnalysisContext
                {
                    TargetText = "טקסט הפרק לבדיקה.",
                    Scope = scope,
                    AnalysisType = type,
                    BookId = bookId,
                    ChapterId = chapter,
                    SceneId = null
                });

        return new UnifiedAnalysisService(
            db,
            router.Object,
            new PromptFactory(),
            new SfdtConversionService(),
            Options.Create(new AiOptions { AnalysisRepair = ShippedAnalysisRepairConfig.Load() }),
            NullLogger<UnifiedAnalysisService>.Instance,
            new AnalysisProgressTracker(),
            context.Object,
            new SuggestionDiffService(),
            new KtivMaleChecker(new HebrewStyleOptions()),
            new AnalysisRepairService(new Mock<IAiRouter>().Object, NullLogger<AnalysisRepairService>.Instance),
            new DynamicTermRepairService(new Mock<IAiRouter>().Object, NullLogger<DynamicTermRepairService>.Instance),
            new StubBookEntityProvider());
    }
}
