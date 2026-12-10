using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Pagedraft.Api.Services.Ai;
using Pagedraft.Api.Services.Ai.Contracts;
using Xunit;

namespace Pagedraft.Api.Tests;

/// <summary>
/// Guards the documented parity contract between <c>Pagedraft.Api/appsettings.json</c> and
/// <c>Pagedraft.Api/appsettings.Production.json</c> for <c>Ai:AnalysisRepair:PerType</c>
/// (docs/ANALYSIS_OUTPUT_REPAIR.md §4.1; the Production block comment says this block "MIRRORS base
/// appsettings.json"). Nothing at runtime enforces that mirror - Production.json fully overrides
/// (not merges with) the base file's Ai:AnalysisRepair block, so an edit to one PerType map that
/// forgets the other silently drifts the per-analysis-type repair gate between environments. This
/// test loads both files independently (mirroring the FindUpward + AddJsonFile pattern used by
/// LanguageEngine/AnalysisRepairSmokeTests.cs) and asserts the two PerType maps are equal - same
/// keys, same bool values.
/// </summary>
public class AnalysisRepairConfigParityTests
{
    [Fact]
    public void PerType_BaseAndProduction_AreEqual()
    {
        var basePath = FindUpward(Path.Combine("Pagedraft.Api", "appsettings.json"));
        var prodPath = FindUpward(Path.Combine("Pagedraft.Api", "appsettings.Production.json"));

        var basePerType = LoadPerType(basePath);
        var prodPerType = LoadPerType(prodPath);

        Assert.True(basePerType is { Count: > 0 },
            $"appsettings.json Ai:AnalysisRepair:PerType was null or empty ({basePath}).");
        Assert.True(prodPerType is { Count: > 0 },
            $"appsettings.Production.json Ai:AnalysisRepair:PerType was null or empty ({prodPath}).");

        var baseKeys = basePerType!.Keys.ToHashSet(StringComparer.Ordinal);
        var prodKeys = prodPerType!.Keys.ToHashSet(StringComparer.Ordinal);

        var onlyInBase = baseKeys.Except(prodKeys).ToList();
        var onlyInProd = prodKeys.Except(baseKeys).ToList();
        Assert.True(onlyInBase.Count == 0 && onlyInProd.Count == 0,
            "Ai:AnalysisRepair:PerType key sets differ between appsettings.json and appsettings.Production.json. " +
            $"Only in appsettings.json: [{string.Join(", ", onlyInBase)}]. " +
            $"Only in appsettings.Production.json: [{string.Join(", ", onlyInProd)}].");

        var mismatched = baseKeys
            .Where(key => basePerType![key] != prodPerType![key])
            .Select(key => $"{key}: base={basePerType![key]} prod={prodPerType![key]}")
            .ToList();
        Assert.True(mismatched.Count == 0,
            "Ai:AnalysisRepair:PerType values differ between appsettings.json and appsettings.Production.json " +
            "for the following key(s), breaking the documented mirror (docs/ANALYSIS_OUTPUT_REPAIR.md §4.1): " +
            string.Join("; ", mismatched));
    }

    // Enum-completeness oracle. PerType_BaseAndProduction_AreEqual only compares the two files to each other,
    // so both could omit the same AnalysisType and stay green. This walks every AnalysisType and requires an
    // explicit in-test decision, so a newly added member fails instead of silently inheriting "off".
    // Per-type pins for the excluded types (Custom, Proofread) live in AnalysisRepairExclusionRegressionTests.cs
    // (the shipped allowlist, all three dispatch switches, Custom's real producer seam); this file does not
    // restate them.

    /// <summary>The verdict for one <see cref="AnalysisType"/> in the hand-authored coverage table.</summary>
    private readonly record struct RepairCoverageEntry(bool Repaired, string? ExclusionReason);

    private static RepairCoverageEntry Repaired() => new(true, null);
    private static RepairCoverageEntry Excluded(string reason) => new(false, reason);

    /// <summary>
    /// The hand-authored decision table, one entry per <see cref="AnalysisType"/> member. This is the oracle,
    /// deliberately not derived from the shipped PerType map (that would pass for any map the code ships).
    /// Like <see cref="ExpectedStagesFor"/>, its <c>_ =&gt;</c> arm throws naming the missing member and what to
    /// do, so adding a case to <see cref="AnalysisType"/> without one here fails instead of passing vacuously.
    /// </summary>
    private static RepairCoverageEntry DecisionFor(AnalysisType type) => type switch
    {
        AnalysisType.Proofread => Excluded(
            "Excluded BY DESIGN, documented (docs/ANALYSIS_OUTPUT_REPAIR.md section 4): its output quotes " +
            "verbatim manuscript spans (original/suggested/span), and repairing them would corrupt the " +
            "suggestion diff."),

        AnalysisType.LineEdit => Repaired(),
        AnalysisType.LinguisticAnalysis => Repaired(),
        AnalysisType.LiteraryAnalysis => Repaired(),

        // BookOverview: Repaired is correct. The key is present-and-true in both files and it is an arm in all
        // three switches. On its only real producer path (BuildBookProfileAsync -> RunRawAsync(structuredJson:
        // null)) both stages blank-guard to a no-op and Summary, its one repairable field, is discarded before
        // persistence, so the key is dead there; a direct POST /analyze with analysisType=BookOverview is still
        // repaired (docs/ANALYSIS_OUTPUT_REPAIR.md section 4.1). Do not reclassify it Excluded: that needs the
        // key absent-or-false, which would silently disable that direct path.
        AnalysisType.BookOverview => Repaired(),

        // Synopsis: Repaired because the deterministic gate keeps its legitimate values from the model.
        // ForeignRunClassifier rule (7b) makes a Title-Case Latin run at a line head (one hard line break is
        // enough) a LEAVE, so a proper noun at a paragraph head is not handed to the repair model, which
        // otherwise transliterates it ("Chekhov" -> "צ'כוב"). Rule (7b) does not make the model better at
        // proper nouns, it stops asking it. See docs/ANALYSIS_OUTPUT_REPAIR.md sections 4.1 / 4.2.
        AnalysisType.Synopsis => Repaired(),

        AnalysisType.CharacterAnalysis => Repaired(),
        AnalysisType.StoryAnalysis => Repaired(),
        AnalysisType.BookReview => Repaired(),
        AnalysisType.Summarization => Repaired(),
        AnalysisType.QA => Repaired(),

        AnalysisType.Custom => Excluded(
            "DeliberatelyExcluded (d1, 2026-07-28; reasoning NARROWED by c1, same date): its instruction is " +
            "user-authored (req.CustomPrompt), so its output is legitimately English / bilingual / quoted / " +
            "tabular - which falsifies the repair layer's \"foreign script = model leakage\" premise - and the " +
            "layer makes ONE sequential model call per foreign WORD with no cap, so a legitimately-English " +
            "answer would be both silently mistranslated and a several-hundred-call GPU wedge on a single-GPU " +
            "host. c1 then MEASURED the real corpus: n=16 rows / 6 distinct instructions / 1 user / 2 books, " +
            "Hebrew script fraction 1.0000 on EVERY row, max offline REPAIR-classified run count 0, rows with " +
            "at least one repair run 0/16 (Wilson 95% CI 0.0-19.4%) - so enabling Custom would clean NOTHING " +
            "on the real data. The exclusion is ALSO enforced structurally: Custom has no dispatch arm in " +
            "ANY of the three switches, so flipping the key alone changes nothing. See the plan's `## d1 decision` and " +
            "`## c1 findings`."),

        _ => throw new ArgumentOutOfRangeException(nameof(type), type,
            $"AnalysisType.{type} was added with NO repair-coverage decision. Add a case to DecisionFor in " +
            "AnalysisRepairConfigParityTests.cs classifying it Repaired (must then be present AND true in " +
            "Ai:AnalysisRepair:PerType in BOTH appsettings.json and appsettings.Production.json - and wire a " +
            "dispatch arm in ALL THREE per-type dispatch switches, GlossaryRepairPass.Apply, " +
            "DynamicTermRepairService.ApplyAsync and AnalysisRepairService.RepairAnalysisAsync, or record the " +
            "uneven coverage WITH a reason in DispatchCoverageFor, or it is dead config) or " +
            "DeliberatelyExcluded (must stay absent, or present-and-false, WITH a one-line reason " +
            "string). See docs/ANALYSIS_OUTPUT_REPAIR.md section 4 and the analysis-repair-pertype-coverage-" +
            "holes plan.")
    };

    /// <summary>
    /// Every <see cref="AnalysisType"/> member must resolve through <see cref="DecisionFor"/>; a new member
    /// with no case throws there, failing this test with a message that says what to do.
    /// A Repaired verdict must be present-and-true in BOTH shipped config files. A DeliberatelyExcluded verdict
    /// must be absent OR present-and-false in both, and that tolerance is load-bearing: the files carry an
    /// explicit <c>"Custom": false</c> while Proofread stays absent on purpose, so both shapes must pass.
    /// </summary>
    [Fact]
    public void EveryAnalysisType_HasAnExplicitRepairCoverageDecision()
    {
        var basePath = FindUpward(Path.Combine("Pagedraft.Api", "appsettings.json"));
        var prodPath = FindUpward(Path.Combine("Pagedraft.Api", "appsettings.Production.json"));
        var basePerType = LoadPerType(basePath) ?? new Dictionary<string, bool>();
        var prodPerType = LoadPerType(prodPath) ?? new Dictionary<string, bool>();

        foreach (var type in Enum.GetValues<AnalysisType>())
        {
            var entry = DecisionFor(type); // throws for an undecided new member
            var typeName = type.ToString();

            if (entry.Repaired)
            {
                var enabledInBase = basePerType.TryGetValue(typeName, out var baseVal) && baseVal;
                var enabledInProd = prodPerType.TryGetValue(typeName, out var prodVal) && prodVal;

                Assert.True(enabledInBase,
                    $"{typeName} is classified Repaired in AnalysisRepairConfigParityTests.DecisionFor, but " +
                    "appsettings.json's Ai:AnalysisRepair:PerType does not have it present-and-true. Either " +
                    "wire it (PerType key in both files + a dispatch arm in each of the three per-type " +
                    "switches - GlossaryRepairPass.Apply, DynamicTermRepairService.ApplyAsync and " +
                    "AnalysisRepairService.RepairAnalysisAsync - or a recorded, reasoned exception in " +
                    "DispatchCoverageFor) or reclassify it DeliberatelyExcluded here with a reason.");
                Assert.True(enabledInProd,
                    $"{typeName} is classified Repaired in AnalysisRepairConfigParityTests.DecisionFor, but " +
                    "appsettings.Production.json's Ai:AnalysisRepair:PerType does not have it present-and-true " +
                    "(Production fully OVERRIDES the base block, so it does not inherit the base file's key). " +
                    "Either wire it there too or reclassify it DeliberatelyExcluded here.");
            }
            else
            {
                Assert.False(string.IsNullOrWhiteSpace(entry.ExclusionReason),
                    $"{typeName} is classified DeliberatelyExcluded in DecisionFor but carries no reason " +
                    "string. Every exclusion needs a one-line reason.");

                var enabledInBase = basePerType.TryGetValue(typeName, out var baseVal) && baseVal;
                var enabledInProd = prodPerType.TryGetValue(typeName, out var prodVal) && prodVal;

                Assert.False(enabledInBase,
                    $"appsettings.json now ships Ai:AnalysisRepair:PerType:{typeName} = true, but this test's " +
                    $"decision table classifies it DeliberatelyExcluded. {entry.ExclusionReason}");
                Assert.False(enabledInProd,
                    $"appsettings.Production.json now ships Ai:AnalysisRepair:PerType:{typeName} = true, but " +
                    $"this test's decision table classifies it DeliberatelyExcluded. {entry.ExclusionReason}");
            }
        }
    }

    /// <summary>
    /// A Repaired type's arms in the three per-type dispatch switches, all reached from
    /// <c>UnifiedAnalysisService.ApplyAnalysisRepairAsync</c> behind one <c>AnalysisRepairGate.Evaluate</c> allowlist,
    /// so a <c>PerType</c> key opens all three. <see cref="EveryRepairedType_HasAnExplicitDispatchCoverageDecision"/>
    /// reads the real arms out of each switch's source. <c>BookReview</c> is in none (each fallback arm says so):
    /// BookReviewService's own glossary + dynamic engine hooks repair it, recorded as <see cref="OwnEngineHook"/>.
    /// </summary>
    /// <param name="GlossaryPass">Arm in <c>GlossaryRepairPass.Apply</c> (deterministic glossary stage).</param>
    /// <param name="DynamicPass">Arm in <c>DynamicTermRepairService.ApplyAsync</c> (span-scoped dynamic stage).</param>
    /// <param name="ValueScopedPass">Arm in <c>AnalysisRepairService.RepairAnalysisAsync</c> (value-scoped LLM stage, only with GuardOnly=false; true ships).</param>
    /// <param name="Reason">Required whenever coverage is not all three; a partial verdict without one is a half-enable.</param>
    private readonly record struct DispatchCoverage(
        bool GlossaryPass, bool DynamicPass, bool ValueScopedPass, string? Reason);

    /// <summary>Wired into all three per-type dispatch switches - the default for a Repaired type.</summary>
    private static DispatchCoverage AllThreeSwitches() => new(true, true, true, null);

    /// <summary>In NO dispatch switch; repaired through its own engine hook (BookReview).</summary>
    private static DispatchCoverage OwnEngineHook(string reason) => new(false, false, false, reason);

    /// <summary>Wired into some switches and not others. Legal ONLY with a stated reason.</summary>
    private static DispatchCoverage PartialCoverage(bool glossary, bool dynamic, bool valueScoped, string reason)
        => new(glossary, dynamic, valueScoped, reason);

    private static DispatchCoverage DispatchCoverageFor(AnalysisType type) => type switch
    {
        AnalysisType.LineEdit => AllThreeSwitches(),
        AnalysisType.LinguisticAnalysis => AllThreeSwitches(),
        AnalysisType.LiteraryAnalysis => AllThreeSwitches(),

        // BookOverview: all-three is CORRECT - it is a genuine dispatch arm in GlossaryRepairPass.Apply,
        // DynamicTermRepairService.ApplyAsync AND AnalysisRepairService.RepairAnalysisAsync, matching the
        // config key being present-and-true in both PerType files. Those arms are simply never reached on
        // the profile-build path (BuildBookProfileAsync -> RunRawAsync(structuredJson: null) blank-guards
        // every stage to a no-op before Summary, its only repairable field, is discarded pre-persistence),
        // which is why it is a NO-OP there rather than a hole - see docs/ANALYSIS_OUTPUT_REPAIR.md section
        // 4.1's BookOverview row for the documented asymmetry (the key IS live on a direct POST /analyze
        // with analysisType=BookOverview). The key is kept and documented; that is not this test's
        // call - do not reclassify this as OwnEngineHook or drop an arm to force it here.
        AnalysisType.BookOverview => AllThreeSwitches(),
        AnalysisType.CharacterAnalysis => AllThreeSwitches(),
        AnalysisType.StoryAnalysis => AllThreeSwitches(),
        AnalysisType.Summarization => AllThreeSwitches(),

        // Synopsis: plain text like Summarization (TryParseStructured's `_ => null` arm covers it), so the two
        // deterministic switches repair the whole prose value (GlossaryRepairPass.RepairPlainText /
        // DynamicTermRepairService.ApplyPlainTextAsync); one arm without the other ships half the layer under
        // Mode=GlossaryThenDynamic.
        // The value-scoped LLM stage is a named exclusion, not a gap: it has no ForeignRunClassifier rule (7b)
        // gate (the deterministic LEAVE for a line-head proper noun) and hands the whole value to the model,
        // which can transliterate such a noun ("Chekhov"); its validator (no new Latin run, length ratio
        // 0.6-1.6) does not catch that. Argument and reversal condition at that switch's `default:` arm; pinned by
        // AnalysisRepairExclusionRegressionTests.ShippedSynopsis_IsDeliberatelyOutsideTheValueScopedLlmStage.
        AnalysisType.Synopsis => PartialCoverage(glossary: true, dynamic: true, valueScoped: false,
            "be-c01 (2026-07-28): DELIBERATELY excluded from the value-scoped LLM stage " +
            "(AnalysisRepairService.RepairAnalysisAsync). That stage has no ForeignRunClassifier rule-(7b) " +
            "gate, and rule (7b) is the entire reason Synopsis cleared the section-18.2 bar in q2 - the only " +
            "measurement of a repair model rewriting Synopsis prose is q1's 83%/1-FP HALT. See that switch's " +
            "`default:` arm for the argument and the reversal condition."),

        AnalysisType.QA => AllThreeSwitches(),
        AnalysisType.BookReview => OwnEngineHook(
            "BookReview is in NONE of the three dispatch switches by design (each one's default/fallback arm " +
            "says so). It is repaired through BookReviewService's own glossary + dynamic ENGINE HOOKS " +
            "(BookReviewService.cs:1139 / :1199), and it never runs the value-scoped LLM stage regardless of " +
            "GuardOnly - the documented `GuardOnly` asymmetry, docs/ANALYSIS_OUTPUT_REPAIR.md section 4.2."),

        _ => throw new ArgumentOutOfRangeException(nameof(type), type,
            $"AnalysisType.{type} is classified Repaired in DecisionFor but has no entry in " +
            "DispatchCoverageFor. Record its coverage across ALL THREE per-type dispatch switches - " +
            "GlossaryRepairPass.Apply, DynamicTermRepairService.ApplyAsync and " +
            "AnalysisRepairService.RepairAnalysisAsync - as AllThreeSwitches(), OwnEngineHook(reason) like " +
            "BookReview, or PartialCoverage(..., reason) if it is deliberately uneven. An allowlist key whose " +
            "dispatch arm was never added is dead config (docs/ANALYSIS_OUTPUT_REPAIR.md section 4).")
    };

    /// <summary>
    /// The three per-type dispatch switches, as (source file, method marker) pairs the arm-set reader below
    /// parses. Order matches <see cref="DispatchCoverage"/>'s three booleans.
    /// </summary>
    private static readonly (string RelativePath, string StartMarker, string EndMarker)[] DispatchSwitchSources =
    {
        (Path.Combine("Pagedraft.Api", "Services", "Analysis", "GlossaryRepairPass.cs"),
            "return type switch", "_ => NoOp(structuredJson, cleanContent),"),
        (Path.Combine("Pagedraft.Api", "Services", "Analysis", "DynamicTermRepairService.cs"),
            "return type switch", "_ => (structuredJson, cleanContent, 0, null),"),
        (Path.Combine("Pagedraft.Api", "Services", "Analysis", "AnalysisRepairService.cs"),
            "switch (type)", "default:")
    };

    /// <summary>
    /// Reads the ACTUAL <c>AnalysisType</c> arm labels out of one dispatch switch's source, so the table
    /// above is verified rather than merely asserted. Comment lines are stripped first (the switches carry
    /// long rationale comments that name other types), then the region between the switch header and its
    /// default/fallback arm is scanned for <c>AnalysisType.X =&gt;</c> or <c>case AnalysisType.X:</c>.
    /// </summary>
    private static HashSet<AnalysisType> ReadDispatchArms(string relativePath, string startMarker, string endMarker)
    {
        var path = FindUpward(relativePath);
        var codeLines = File.ReadAllLines(path)
            .Where(line =>
            {
                var t = line.TrimStart();
                return !t.StartsWith("//", StringComparison.Ordinal) && !t.StartsWith("*", StringComparison.Ordinal);
            })
            .ToList();
        var source = string.Join("\n", codeLines);

        var start = source.IndexOf(startMarker, StringComparison.Ordinal);
        Assert.True(start >= 0,
            $"Could not find the dispatch switch header \"{startMarker}\" in {path}. The switch was renamed or " +
            "restructured; update DispatchSwitchSources so this oracle keeps reading the real arm set.");

        // The header must be UNIQUE in the file. IndexOf takes the FIRST occurrence, so a second switch with
        // the same header added ABOVE the dispatch switch would silently retarget this parse at a different
        // switch - the one failure mode of a source-reading oracle that could go wrong QUIETLY rather than red.
        Assert.True(source.IndexOf(startMarker, start + 1, StringComparison.Ordinal) < 0,
            $"The dispatch switch header \"{startMarker}\" occurs more than once in {path}, so this oracle can " +
            "no longer tell which switch it is reading (it takes the first). Give the dispatch switch a unique " +
            "marker in DispatchSwitchSources before trusting this test.");
        var end = source.IndexOf(endMarker, start, StringComparison.Ordinal);
        Assert.True(end > start,
            $"Could not find the fallback arm \"{endMarker}\" after the switch header in {path}. Update " +
            "DispatchSwitchSources so this oracle keeps reading the real arm set.");

        var body = source[start..end];
        var arms = new HashSet<AnalysisType>();
        foreach (Match m in Regex.Matches(body, @"(?:case\s+)?AnalysisType\.(\w+)\s*(?:=>|:)"))
        {
            if (Enum.TryParse<AnalysisType>(m.Groups[1].Value, out var parsed)) arms.Add(parsed);
        }

        Assert.True(arms.Count > 0,
            $"Parsed ZERO dispatch arms out of {path} between \"{startMarker}\" and \"{endMarker}\" - the " +
            "oracle would pass vacuously. Fix the markers/regex before trusting this test.");
        return arms;
    }

    /// <summary>
    /// The same explicit decision as <see cref="EveryAnalysisType_HasAnExplicitRepairCoverageDecision"/>, one
    /// layer down: every Repaired type needs a stated coverage answer across all three dispatch switches, so a
    /// type with a PerType key and no matching arm cannot slip through. It (a) forces the decision, (b) reads
    /// the real arm labels out of each switch's source and asserts the table matches, so a half-enable goes
    /// red, and (c) requires a reason for any coverage that is not all three, so one is never recorded silently.
    /// </summary>
    [Fact]
    public void EveryRepairedType_HasAnExplicitDispatchCoverageDecision()
    {
        var actualArms = DispatchSwitchSources
            .Select(s => ReadDispatchArms(s.RelativePath, s.StartMarker, s.EndMarker))
            .ToArray();
        var switchNames = new[]
        {
            "GlossaryRepairPass.Apply (deterministic glossary stage)",
            "DynamicTermRepairService.ApplyAsync (span-scoped dynamic stage)",
            "AnalysisRepairService.RepairAnalysisAsync (value-scoped LLM stage, GuardOnly=false)"
        };

        foreach (var type in Enum.GetValues<AnalysisType>())
        {
            if (!DecisionFor(type).Repaired) continue;
            var coverage = DispatchCoverageFor(type); // throws for a Repaired type with no decision
            var claimed = new[] { coverage.GlossaryPass, coverage.DynamicPass, coverage.ValueScopedPass };

            // (b) The recorded verdict must match the arms that are ACTUALLY in each switch's source.
            for (var i = 0; i < claimed.Length; i++)
            {
                var present = actualArms[i].Contains(type);
                Assert.True(claimed[i] == present,
                    $"DispatchCoverageFor({type}) records {(claimed[i] ? "an arm" : "NO arm")} in " +
                    $"{switchNames[i]}, but the source {(present ? "HAS" : "does NOT have")} one. Either wire " +
                    "the arm or update the verdict (and, if the coverage is deliberately uneven, state the " +
                    "reason via PartialCoverage). An allowlisted type wired into only some of the three " +
                    "switches ships a fraction of the layer - that is the f2/Synopsis defect this oracle " +
                    "exists to catch (docs/ANALYSIS_OUTPUT_REPAIR.md section 4.1).");
            }

            // (c) Anything other than full three-switch coverage must carry a stated reason.
            if (claimed.Any(c => !c))
            {
                Assert.False(string.IsNullOrWhiteSpace(coverage.Reason),
                    $"{type} is classified Repaired but is NOT wired into all three dispatch switches " +
                    $"(glossary={coverage.GlossaryPass}, dynamic={coverage.DynamicPass}, " +
                    $"valueScoped={coverage.ValueScopedPass}) and carries NO reason. Uneven coverage is only " +
                    "acceptable as a RECORDED decision: use OwnEngineHook(reason) or " +
                    "PartialCoverage(..., reason) and say why, at the switch that drops it as well.");
            }
        }
    }

    // Ai:AnalysisRepair:Mode is the other value that must mirror across the two files (both carry
    // GlossaryThenDynamic; docs §13, §15). Like PerType, Production.json fully overrides (not merges with) the
    // base Ai:AnalysisRepair block, so a Mode flip in one file that forgets the other silently drifts the
    // repair-stage selection between environments - this guards that they stay identical.
    [Fact]
    public void Mode_BaseAndProduction_AreEqual()
    {
        var basePath = FindUpward(Path.Combine("Pagedraft.Api", "appsettings.json"));
        var prodPath = FindUpward(Path.Combine("Pagedraft.Api", "appsettings.Production.json"));

        var baseMode = LoadMode(basePath);
        var prodMode = LoadMode(prodPath);

        Assert.False(string.IsNullOrWhiteSpace(baseMode),
            $"appsettings.json Ai:AnalysisRepair:Mode was null or empty ({basePath}).");
        Assert.False(string.IsNullOrWhiteSpace(prodMode),
            $"appsettings.Production.json Ai:AnalysisRepair:Mode was null or empty ({prodPath}).");

        Assert.True(string.Equals(baseMode, prodMode, StringComparison.Ordinal),
            "Ai:AnalysisRepair:Mode differs between appsettings.json and appsettings.Production.json " +
            $"(base={baseMode}, prod={prodMode}), breaking the documented mirror (docs/ANALYSIS_OUTPUT_REPAIR.md §13/§15).");
    }

    /// <summary>
    /// Pins the null-check-comes-FIRST ordering at its source, mechanically rather than only in
    /// prose: <see cref="AnalysisRepairGate.Evaluate"/>'s xmldoc states that an <see
    /// cref="AnalysisRepairGateReason.Allowed"/> return implies <c>cfg is not null</c>, a guarantee
    /// <see cref="Analysis.UnifiedAnalysisService.ApplyAnalysisRepairAsync"/> relies on to dereference
    /// <c>cfg!</c> without its own null check. This test binds that guarantee to the actual method so a
    /// future edit to <c>Evaluate</c> (reordering checks, or adding a fifth reason ahead of the null check)
    /// fails here instead of only risking an NRE at the distant call site.
    /// </summary>
    [Fact]
    public void Evaluate_NullConfig_ReturnsNullConfigReason()
    {
        Assert.Equal(AnalysisRepairGateReason.NullConfig, AnalysisRepairGate.Evaluate(null, "Summarization"));
    }

    /// <summary>
    /// <c>Ai:AnalysisRepair:SummaryBatchWindowChapters</c> is the third value that must mirror across
    /// the two files. It bounds how many chapters <c>SummarizeChaptersCoreAsync</c> summarizes and repairs
    /// before it COMMITS, so a divergence is not cosmetic: a prod value silently larger than the base one
    /// re-widens the all-or-nothing persist window that this key exists to bound. Same override hazard as
    /// PerType and Mode - Production.json fully replaces the base block.
    /// </summary>
    [Fact]
    public void SummaryBatchWindowChapters_BaseAndProduction_AreEqual()
    {
        var basePath = FindUpward(Path.Combine("Pagedraft.Api", "appsettings.json"));
        var prodPath = FindUpward(Path.Combine("Pagedraft.Api", "appsettings.Production.json"));

        var baseWindow = LoadSummaryBatchWindow(basePath);
        var prodWindow = LoadSummaryBatchWindow(prodPath);

        Assert.True(baseWindow.HasValue,
            $"appsettings.json has no Ai:AnalysisRepair:SummaryBatchWindowChapters value ({basePath}).");
        Assert.True(prodWindow.HasValue,
            $"appsettings.Production.json has no Ai:AnalysisRepair:SummaryBatchWindowChapters value ({prodPath}). " +
            "Production fully OVERRIDES the base Ai:AnalysisRepair block, so an absent key here does not " +
            "inherit the base value - it falls back to the AnalysisRepairOptions class default.");

        Assert.True(baseWindow == prodWindow,
            "Ai:AnalysisRepair:SummaryBatchWindowChapters differs between appsettings.json and " +
            $"appsettings.Production.json (base={baseWindow}, prod={prodWindow}), so the chapter-summary " +
            "checkpoint window - the bound on how much work one abort can discard - is not the same in the " +
            "two environments.");

        // The shipped value must be POSITIVE. A non-positive value is clamped to the default at runtime
        // (BookIntelligenceService.ResolveSummaryBatchWindow), so a 0 or -1 here would not restore the
        // all-or-nothing persist, but it WOULD mean the file no longer says what actually runs.
        Assert.True(baseWindow!.Value > 0,
            $"appsettings.json ships Ai:AnalysisRepair:SummaryBatchWindowChapters={baseWindow}, which is " +
            "clamped to the class default at runtime - the config no longer states the window in effect.");
    }

    /// <summary>
    /// The companion to the parity check: the shipped value must actually REACH
    /// <see cref="AnalysisRepairOptions.SummaryBatchWindowChapters"/>. Both files currently ship the same
    /// number as the class default, so an equality check against the default would prove nothing - this
    /// compares the bound value to the RAW string in the JSON, which catches a misspelled or moved key.
    /// </summary>
    [Theory]
    [InlineData("appsettings.json")]
    [InlineData("appsettings.Production.json")]
    public void ShippedSummaryBatchWindow_BindsIntoAiOptions(string fileName)
    {
        var path = FindUpward(Path.Combine("Pagedraft.Api", fileName));
        var config = new ConfigurationBuilder().AddJsonFile(path).Build();

        var ai = config.GetSection("Ai").Get<AiOptions>();
        Assert.NotNull(ai);
        Assert.NotNull(ai!.AnalysisRepair);

        var raw = config.GetSection("Ai:AnalysisRepair:SummaryBatchWindowChapters").Value;
        Assert.False(string.IsNullOrWhiteSpace(raw),
            $"{fileName} has no Ai:AnalysisRepair:SummaryBatchWindowChapters value ({path}).");
        Assert.True(int.TryParse(raw, out var expected),
            $"{fileName} ships a non-integer Ai:AnalysisRepair:SummaryBatchWindowChapters=\"{raw}\".");
        Assert.True(expected == ai.AnalysisRepair!.SummaryBatchWindowChapters,
            $"{fileName} ships Ai:AnalysisRepair:SummaryBatchWindowChapters=\"{raw}\" but it bound to " +
            $"{ai.AnalysisRepair.SummaryBatchWindowChapters} - the config value is not reaching " +
            "AiOptions.AnalysisRepair.SummaryBatchWindowChapters.");
    }

    // The shipped Mode vs the code path. AiOptions keeps the class default at AnalysisRepairMode.Glossary (the
    // safe posture for programmatic and test construction) while the appsettings files ship their own value,
    // so every `new AnalysisRepairOptions()` exercises glossary-only. These tests bind the real appsettings
    // into AiOptions and assert the bound Mode drives the stage selection the repair layer takes.
    // The expectation is derived from the bound value, never hard-coded: the contract is "whatever Mode ships,
    // the stage predicates agree with it", not "Mode is X", so moving the shipped value neither breaks nor
    // silently re-pins these tests.

    /// <summary>
    /// The canonical stage table, restated here INDEPENDENTLY of the production predicate pair
    /// (<see cref="AnalysisRepairModeExtensions"/>) so the test is a real oracle rather than a tautology.
    /// Throws on an unknown mode, so ADDING A FIFTH <see cref="AnalysisRepairMode"/> without deciding which
    /// stages it selects fails <see cref="EveryDefinedMode_IsCoveredByTheStageTable"/> instead of silently
    /// defaulting somewhere.
    /// </summary>
    private static (bool Glossary, bool Dynamic) ExpectedStagesFor(AnalysisRepairMode mode) => mode switch
    {
        AnalysisRepairMode.Off => (false, false),
        AnalysisRepairMode.Glossary => (true, false),
        AnalysisRepairMode.Dynamic => (false, true),
        AnalysisRepairMode.GlossaryThenDynamic => (true, true),
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode,
            "A new AnalysisRepairMode was added without deciding which repair stages it selects. Add it to " +
            "ExpectedStagesFor AND to AnalysisRepairModeExtensions.RunsGlossary/RunsDynamic (Services/Ai/AiOptions.cs), " +
            "then re-check every stage gate that consumes them.")
    };

    /// <summary>
    /// Pins the predicate pair over ALL FOUR modes. This is the shared gate that UnifiedAnalysisService's two
    /// repair stages AND BookReviewService's two engine hooks all consume, so pinning it here pins every seam.
    /// </summary>
    [Theory]
    [InlineData(AnalysisRepairMode.Off, false, false)]
    [InlineData(AnalysisRepairMode.Glossary, true, false)]
    [InlineData(AnalysisRepairMode.Dynamic, false, true)]
    [InlineData(AnalysisRepairMode.GlossaryThenDynamic, true, true)]
    public void StagePredicates_PinnedForEveryMode(AnalysisRepairMode mode, bool runsGlossary, bool runsDynamic)
    {
        Assert.Equal(runsGlossary, mode.RunsGlossary());
        Assert.Equal(runsDynamic, mode.RunsDynamic());
    }

    /// <summary>
    /// Guards the replicated-gate hazard at its source: every DEFINED enum value must have an explicit
    /// stage decision. A fifth mode added to the enum without updating the predicate pair trips this.
    /// </summary>
    [Fact]
    public void EveryDefinedMode_IsCoveredByTheStageTable()
    {
        foreach (var mode in Enum.GetValues<AnalysisRepairMode>())
        {
            var expected = ExpectedStagesFor(mode); // throws if a new mode was added without a decision
            Assert.Equal(expected.Glossary, mode.RunsGlossary());
            Assert.Equal(expected.Dynamic, mode.RunsDynamic());
        }
    }

    [Theory]
    [InlineData("appsettings.json")]
    [InlineData("appsettings.Production.json")]
    public void ShippedMode_BindsIntoAiOptions_AndDrivesTheStageSelection(string fileName)
    {
        var path = FindUpward(Path.Combine("Pagedraft.Api", fileName));
        var config = new ConfigurationBuilder().AddJsonFile(path).Build();

        var ai = config.GetSection("Ai").Get<AiOptions>();
        Assert.NotNull(ai);
        Assert.NotNull(ai!.AnalysisRepair);

        var mode = ai.AnalysisRepair!.Mode;

        // (1) The bound value came from the FILE, not from the class default: compare the bound enum to the
        //     RAW STRING in the JSON. If the key were ever misspelled/removed, the binder would silently leave
        //     the class default here and this assertion catches it.
        var raw = config.GetSection("Ai:AnalysisRepair:Mode").Value;
        Assert.False(string.IsNullOrWhiteSpace(raw), $"{fileName} has no Ai:AnalysisRepair:Mode value ({path}).");
        Assert.True(string.Equals(raw, mode.ToString(), StringComparison.OrdinalIgnoreCase),
            $"{fileName} ships Ai:AnalysisRepair:Mode=\"{raw}\" but it bound to AnalysisRepairMode.{mode} - " +
            "the config value is not reaching AiOptions.AnalysisRepair.Mode.");

        // (2) The bound value is a DEFINED enum member. Enum binding accepts NUMERIC strings, so a stray
        //     "9" would bind to an undefined (AnalysisRepairMode)9 that satisfies neither stage predicate and
        //     would silently behave like Off. (An unrecognised NAME throws at bind time - pinned by
        //     InvalidModeName_ThrowsAtBindTime below - but the numeric hole does not, so guard it here.)
        Assert.True(Enum.IsDefined(mode),
            $"{fileName} ships Ai:AnalysisRepair:Mode=\"{raw}\", which bound to the UNDEFINED enum value " +
            $"({(int)mode}). It would select NO repair stage - a silent Off.");

        // (3) The shipped Mode drives the stage selection the repair layer actually takes. Both
        //     UnifiedAnalysisService.ApplyAnalysisRepairAsync (glossary stage + dynamic stage) and the
        //     BookReviewService engine hooks (glossary hook + dynamic hook) gate on exactly these two
        //     predicates, so asserting them here asserts all four seams. DERIVED from the bound value.
        var expected = ExpectedStagesFor(mode);
        Assert.Equal(expected.Glossary, mode.RunsGlossary());
        Assert.Equal(expected.Dynamic, mode.RunsDynamic());

        // (4) Sanity: the Mode knob is layered UNDER Enabled, so a shipped Enabled=false would make the whole
        //     stage question moot. Both files ship Enabled=true; assert it so the Mode assertions above stay
        //     load-bearing rather than vacuous.
        Assert.True(ai.AnalysisRepair.Enabled,
            $"{fileName} ships Ai:AnalysisRepair:Enabled=false, so the Mode above selects nothing at runtime.");
    }

    /// <summary>
    /// Pins what the configuration binder does with an UNRECOGNISED Mode name: it THROWS
    /// (InvalidOperationException wrapping the EnumConverter's parse failure) rather than silently falling
    /// back to the class default or to Off. That fail-fast is the behaviour we want from a typo in the
    /// shipped config - a silent fallback would disable a repair stage in production with no signal.
    /// </summary>
    [Fact]
    public void InvalidModeName_ThrowsAtBindTime()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Ai:AnalysisRepair:Enabled"] = "true",
                ["Ai:AnalysisRepair:Mode"] = "Glossry" // typo
            })
            .Build();

        var ex = Assert.Throws<InvalidOperationException>(() => config.GetSection("Ai").Get<AiOptions>());
        Assert.Contains("Ai:AnalysisRepair:Mode", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The companion hazard: a NUMERIC Mode string does NOT throw - the binder happily produces an undefined
    /// enum value, which selects neither stage (a silent Off). Nothing in the binder catches this, which is
    /// why ShippedMode_BindsIntoAiOptions_AndDrivesTheStageSelection asserts Enum.IsDefined on the real files.
    /// </summary>
    [Fact]
    public void OutOfRangeNumericMode_BindsToAnUndefinedValue_ThatSelectsNoStage()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Ai:AnalysisRepair:Enabled"] = "true",
                ["Ai:AnalysisRepair:Mode"] = "99"
            })
            .Build();

        var ai = config.GetSection("Ai").Get<AiOptions>();
        var mode = ai!.AnalysisRepair!.Mode;

        Assert.False(Enum.IsDefined(mode));
        Assert.False(mode.RunsGlossary());
        Assert.False(mode.RunsDynamic());
    }

    private static Dictionary<string, bool>? LoadPerType(string path)
    {
        var config = new ConfigurationBuilder().AddJsonFile(path).Build();
        return config.GetSection("Ai:AnalysisRepair:PerType").Get<Dictionary<string, bool>>();
    }

    private static int? LoadSummaryBatchWindow(string path)
    {
        var config = new ConfigurationBuilder().AddJsonFile(path).Build();
        var raw = config.GetSection("Ai:AnalysisRepair:SummaryBatchWindowChapters").Value;
        return int.TryParse(raw, out var value) ? value : null;
    }

    private static string? LoadMode(string path)
    {
        var config = new ConfigurationBuilder().AddJsonFile(path).Build();
        return config.GetSection("Ai:AnalysisRepair:Mode").Value;
    }

    // Same as LanguageEngine/AnalysisRepairSmokeTests.FindUpward: walks up from the test assembly's
    // output directory to locate the API project's appsettings files.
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
