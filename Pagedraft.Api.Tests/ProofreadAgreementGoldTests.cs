using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Pagedraft.Api.Services.Ai;
using Pagedraft.Api.Services.Ai.Contracts;
using Xunit;

// Bound through using ALIASES, not a namespace import. Same convention as ProofreadEnglishGoldTests.
using ProofreadQualityTests = Pagedraft.Api.Tests.LanguageEngine.ProofreadQualityTests;
using HebrewRegressionCase = Pagedraft.Api.Tests.LanguageEngine.HebrewRegressionCase;
using ProofreadCorrection = Pagedraft.Api.Tests.LanguageEngine.ProofreadCorrection;
using GoldPromptSurface = Pagedraft.Api.Tests.LanguageEngine.GoldPromptSurface;
using GoldPromptSurfaces = Pagedraft.Api.Tests.LanguageEngine.GoldPromptSurfaces;
using GoldCaseScore = Pagedraft.Api.Tests.LanguageEngine.GoldCaseScore;
using ModelScore = Pagedraft.Api.Tests.LanguageEngine.ProofreadQualityTests.ModelScore;

namespace Pagedraft.Api.Tests;

/// <summary>
/// No-model guard for the character-agreement gold class (<c>agree-*</c> in proofread-gold.json) and its
/// per-case character-register injection. The data's live consumer is a skip-by-default live-GPU
/// benchmark, so this is the standing gate for a malformed agreement entry, a register that stops
/// rendering, and the register path moving the prompt surface of the register-less cases, which would
/// invalidate every number recorded for them. Composed prompts are asserted by driving the real AiRouter
/// through a capturing provider, the same seam AiRouterTests uses, so what is checked is the string a
/// provider would receive.
///
/// The ~700-line ceiling is WAIVED: every test guards one artifact through one set of shared span
/// helpers, and a split would duplicate or export them. If a second gold file needs these guards, move
/// the helpers, not the tests.
///
/// Read TestData/README.md ("How to add a character-agreement case") before adding an agree-* entry.
/// </summary>
public class ProofreadAgreementGoldTests
{
    private const string NamePrefix = "agree-name-";
    private const string RegisterPrefix = "agree-register-";
    private const string PreservePrefix = "agree-preserve-";
    private const string AgreementPrefix = "agree-";

    private static HebrewRegressionCase[] LoadGold() => ProofreadQualityTests.LoadProofreadGold();

    private static HebrewRegressionCase[] Bucket(string prefix) =>
        LoadGold().Where(c => c.Id.StartsWith(prefix, StringComparison.Ordinal)).ToArray();

    private static HebrewRegressionCase Case(string id) =>
        LoadGold().Single(c => string.Equals(c.Id, id, StringComparison.Ordinal));

    [Fact]
    public void AgreementClass_LoadsFromTheGold_WithAllThreeBuckets()
    {
        var cases = LoadGold();
        Assert.NotEmpty(cases);

        // Ids stay unique across the WHOLE file (the bake-off subsets by id).
        var ids = cases.Select(c => c.Id).ToArray();
        Assert.Equal(ids.Length, ids.Distinct(StringComparer.Ordinal).Count());

        Assert.NotEmpty(Bucket(NamePrefix));
        Assert.NotEmpty(Bucket(RegisterPrefix));
        Assert.NotEmpty(Bucket(PreservePrefix));

        // A population, not a handful of anecdotes: 15-25 entries.
        var agreement = Bucket(AgreementPrefix);
        Assert.InRange(agreement.Length, 15, 25);
        Assert.All(agreement, c => Assert.StartsWith("he", c.Language, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void AgreementRecallEntries_AreWellFormed_AndCarryARegister()
    {
        var recall = Bucket(NamePrefix).Concat(Bucket(RegisterPrefix)).ToArray();
        Assert.NotEmpty(recall);

        Assert.All(recall, c =>
        {
            Assert.False(string.IsNullOrWhiteSpace(c.Input), $"{c.Id}: empty input");

            // Every recall entry states what must be fixed...
            Assert.True((c.ExpectedCorrections?.Length ?? 0) > 0, $"{c.Id}: no expectedCorrections");
            Assert.All(c.ExpectedCorrections!, e =>
            {
                Assert.False(string.IsNullOrWhiteSpace(e.Original), $"{c.Id}: expected correction with empty original");
                Assert.False(string.IsNullOrWhiteSpace(e.Suggested), $"{c.Id}: expected correction with empty suggested");
                Assert.Contains(e.Original, c.Input);
            });

            // ...and is NOT a shouldHaveNoChanges case.
            Assert.NotEqual(true, c.ShouldHaveNoChanges);

            // ...and carries the register, because the whole class is measured on the register surface.
            Assert.True((c.CharacterRegister?.Length ?? 0) > 0, $"{c.Id}: recall entry without a characterRegister");
            Assert.All(c.CharacterRegister!, e =>
            {
                Assert.False(string.IsNullOrWhiteSpace(e.Name), $"{c.Id}: register entry without a name");
                Assert.True(e.Gender is "male" or "female" or "unknown",
                    $"{c.Id}: register gender '{e.Gender}' is not one of the production literals");
            });

            // ...and names the plausible WRONG form at EVERY span it expects fixed, so a
            // right-span/wrong-form "fix" shows up in the overreach column instead of being credited
            // as recall by the span-only matcher.
            AssertEveryExpectedFixCarriesANearMissGuard(c);

            // ...and every forbidden span it declares is a WORD of its own input: an absent span is inert,
            // and an infix of another word aligns on a fragment.
            var strayForbiddens = NonWordAlignedForbiddens(c);
            Assert.True(strayForbiddens.Count == 0, string.Join("\n  ", strayForbiddens));
        });
    }

    /// <summary>
    /// Every EXPECTED CORRECTION, not just every case, needs a non-empty <c>forbiddenCorrections</c> entry
    /// naming a plausible wrong form at the SAME span (TestData/README.md, "The near-miss trap"):
    /// <c>CorrectionsMatch</c> credits a hit on span alignment alone and agreement repairs are
    /// single-letter, so an unguarded span scores a wrong-gender "fix" as a HIT. The non-empty floor lives
    /// here, not in the caller, so an empty <c>expectedCorrections</c> cannot make the rule vacuous. "Same
    /// span" is <see cref="SpansOverlapInInput"/>, the pairing the trip test uses, so the guard demanded
    /// here is the guard that test proves fires.
    /// </summary>
    private static void AssertEveryExpectedFixCarriesANearMissGuard(HebrewRegressionCase c)
    {
        var expected = c.ExpectedCorrections ?? Array.Empty<ProofreadCorrection>();
        Assert.True(expected.Length > 0,
            $"{c.Id}: a recall entry with no expectedCorrections cannot be guarded, and would make the " +
            "per-expected-correction near-miss rule below vacuous for this case.");

        // Only the near-miss shape counts: an EMPTY suggested ("do not touch this span") on an expected
        // fix's span would swallow the correct fix itself (README: "Do NOT leave `Suggested` empty on a
        // forbidden that targets the RECALL span").
        var nearMiss = (c.ForbiddenCorrections ?? Array.Empty<ProofreadCorrection>())
            .Where(f => !string.IsNullOrWhiteSpace(f.Suggested))
            .ToArray();

        var unguarded = expected
            .Where(e => !nearMiss.Any(f => SpansOverlapInInput(c.Input, e.Original, f.Original)))
            .Select(e => $"[{e.Original} -> {e.Suggested}]")
            .ToArray();

        Assert.True(unguarded.Length == 0,
            $"{c.Id}: {unguarded.Length} of {expected.Length} expected correction(s) have NO non-empty " +
            "forbiddenCorrections entry at their own span, so a model that finds the span and writes the " +
            "WRONG form there is credited as a recall HIT by the span-only CorrectionsMatch. Add a " +
            "near-miss forbidden naming a plausible wrong form for each of: " + string.Join(", ", unguarded));
    }

    [Fact]
    public void AgreementPreservationEntries_ExpectNoChanges_AndNameTheOverreach()
    {
        var preserve = Bucket(PreservePrefix);
        Assert.NotEmpty(preserve);

        Assert.All(preserve, c =>
        {
            Assert.Equal(true, c.ShouldHaveNoChanges);
            Assert.Null(c.ExpectedCorrections);
            Assert.True((c.ForbiddenCorrections?.Length ?? 0) > 0, $"{c.Id}: preservation entry names no overreach");
            // Word level, not plain containment, which also passes for an INFIX of another word. Same
            // check as the recall entries.
            var strayForbiddens = NonWordAlignedForbiddens(c);
            Assert.True(strayForbiddens.Count == 0, string.Join("\n  ", strayForbiddens));
        });

        // The three preservation shapes, keyed on structural facts rather than notes:
        // (a) correct agreement adjacent to a register name: an entry whose forbidden edit would
        //     de-gender an already-correct verb (empty suggested = must not touch that span at all);
        Assert.Contains(preserve, c => c.ForbiddenCorrections!.Any(f => string.IsNullOrEmpty(f.Suggested)));
        // (b) the analytic-object -> synthetic-suffixed register shift, generalized over 3 verbs:
        //     a forbidden whose ORIGINAL contains the analytic object pronoun and whose SUGGESTED does not.
        var registerShift = preserve
            .Where(c => c.ForbiddenCorrections!.Any(f =>
                (f.Original.Contains(" אותה", StringComparison.Ordinal) || f.Original.Contains(" אותו", StringComparison.Ordinal)) &&
                !string.IsNullOrEmpty(f.Suggested) &&
                !f.Suggested.Contains("אות", StringComparison.Ordinal)))
            .ToArray();
        Assert.True(registerShift.Length >= 3,
            $"expected >= 3 analytic-object register-shift guards, found {registerShift.Length}");
        // (c) at least two unnamed-referent cases whose register names NOBODY appearing in the input,
        //     so any agreement rewrite there is pure over-correction.
        var unnamed = preserve
            .Where(c => (c.CharacterRegister?.Length ?? 0) > 0 &&
                        c.CharacterRegister!.All(r => !c.Input.Contains(r.Name, StringComparison.Ordinal)))
            .ToArray();
        Assert.True(unnamed.Length >= 2,
            $"expected >= 2 unnamed-referent (register mentions no one in the text) cases, found {unnamed.Length}");
    }

    /// <summary>
    /// The axes the class must span, asserted on structure rather than on prose notes.
    /// Symmetry matters more than volume here: a class with only "female subject, masculine verb"
    /// entries cannot distinguish a model that reads the register from a model that always feminizes.
    /// </summary>
    [Fact]
    public void AgreementRecall_SpansBothErrorDirections_AndBothAttributeSources()
    {
        var recall = Bucket(NamePrefix).Concat(Bucket(RegisterPrefix)).ToArray();

        // Attribute source: both subsets are populated, and a report slices them by prefix alone.
        Assert.True(Bucket(NamePrefix).Length >= 5);
        Assert.True(Bucket(RegisterPrefix).Length >= 5);

        // Both error directions, derived from the MORPHOLOGY of the expected fix, not the notes: Hebrew
        // marks the feminine by a final ה/ת. Pairs feminine-marked on both sides (ענה->ענתה) count for
        // neither direction.
        var toFeminine = recall.Where(c => c.ExpectedCorrections!.Any(e => !FeminineMarked(e.Original) && FeminineMarked(e.Suggested))).ToArray();
        var toMasculine = recall.Where(c => c.ExpectedCorrections!.Any(e => FeminineMarked(e.Original) && !FeminineMarked(e.Suggested))).ToArray();
        Assert.True(toFeminine.Length >= 3, $"female-subject (masculine form -> feminine) entries: {toFeminine.Length}");
        Assert.True(toMasculine.Length >= 3, $"male-subject (feminine form -> masculine) entries: {toMasculine.Length}");

        // Two-character sentences where only ONE referent is wrong: the register holds two characters,
        // both are named in the text, and a span is pinned must-not-touch.
        var twoCharacterSingleError = recall
            .Where(c => (c.CharacterRegister?.Length ?? 0) >= 2 &&
                        c.CharacterRegister!.All(r => c.Input.Contains(r.Name, StringComparison.Ordinal)) &&
                        (c.ForbiddenCorrections ?? Array.Empty<ProofreadCorrection>())
                            .Any(f => string.IsNullOrEmpty(f.Suggested)))
            .ToArray();
        Assert.True(twoCharacterSingleError.Length >= 2,
            $"expected >= 2 two-character/one-error entries, found {twoCharacterSingleError.Length}");

        // Dialogue-attribution position (the quote marks are the structural tell).
        Assert.Contains(recall, c => c.Input.Contains('״'));
    }

    /// <summary>
    /// True when the LAST token of a span carries a Hebrew feminine ending (ה / ת). A deliberately
    /// crude morphological test, used only to prove the class spans both error directions.
    /// </summary>
    private static bool FeminineMarked(string span)
    {
        var last = span.Trim().Split(' ').LastOrDefault() ?? string.Empty;
        return last.EndsWith("ה", StringComparison.Ordinal) || last.EndsWith("ת", StringComparison.Ordinal);
    }

    private sealed class CapturingProvider : IAiAnalysisProvider
    {
        public ResolvedAiRequest? Captured { get; private set; }

        public Task<AiResponse> CompleteAsync(ResolvedAiRequest request, CancellationToken cancellationToken = default)
        {
            Captured = request;
            return Task.FromResult(new AiResponse { Content = request.InputText, Provider = "Fake", Model = request.Selection.Model });
        }
    }

    private static async Task<ResolvedAiRequest> ComposeAsync(HebrewRegressionCase c)
    {
        var provider = new CapturingProvider();
        var router = new AiRouter(
            Options.Create(new AiOptions { DefaultProvider = "Fake", DefaultModel = "m" }),
            new PromptFactory(),
            new Dictionary<string, IAiAnalysisProvider> { ["Fake"] = provider });

        await router.CompleteAsync(ProofreadQualityTests.BuildGoldRequest(c));
        Assert.NotNull(provider.Captured);
        return provider.Captured!;
    }

    [Fact]
    public async Task RegisterCase_ComposedPrompt_CarriesTheProductionCharacterRegisterBlock()
    {
        var c = Case("agree-name-01");
        var resolved = await ComposeAsync(c);

        // PromptFactory.AppendSection's marker lines use "\n"; the break between character rows is
        // FormatCharacters' StringBuilder.AppendLine, i.e. Environment.NewLine. Pinned literally, not
        // rebuilt from the same helpers, so a format change is a decision, not a silent surface move.
        var expectedBlock =
            "[CHARACTER_REGISTER]\n" +
            "- סבסטיאן [male]" + Environment.NewLine +
            "- נעמי [female]\n" +
            "[/CHARACTER_REGISTER]\n\n";
        Assert.Contains(expectedBlock, resolved.Instruction);
        Assert.StartsWith(expectedBlock, resolved.Instruction);

        // The ProofreadHe body must follow and TELL the model what the block is for: the short
        // instruction never mentions CHARACTER_REGISTER.
        const string registerUsageSentence = "אם מופיע [CHARACTER_REGISTER] — השתמש בו לאימות התאמת מין";
        Assert.Contains(registerUsageSentence, resolved.Instruction);

        // ...and the router appends the SHORT pipeline instruction after both: the long+short
        // concatenation of a production Proofread call.
        var shortPipeline = new PromptFactory().GetPrompt(AiTaskType.Proofread, c.Language).Instruction;
        Assert.Contains(shortPipeline, resolved.Instruction);

        var blockAt = resolved.Instruction.IndexOf(expectedBlock, StringComparison.Ordinal);
        var bodyAt = resolved.Instruction.IndexOf(registerUsageSentence, StringComparison.Ordinal);
        var shortAt = resolved.Instruction.IndexOf(shortPipeline, StringComparison.Ordinal);
        Assert.True(blockAt < bodyAt && bodyAt < shortAt,
            $"expected order register-block ({blockAt}) < ProofreadHe body ({bodyAt}) < short pipeline ({shortAt})");

        Assert.Equal(c.Input, resolved.InputText);
    }

    [Fact]
    public async Task EveryRegisterCase_RendersEveryDeclaredCharacterIntoThePrompt()
    {
        foreach (var c in Bucket(AgreementPrefix))
        {
            var resolved = await ComposeAsync(c);
            Assert.Contains("[CHARACTER_REGISTER]", resolved.Instruction);
            foreach (var r in c.CharacterRegister!)
                Assert.Contains($"- {r.Name} [{r.Gender}]", resolved.Instruction);
        }
    }

    /// <summary>
    /// A gold case with no register keeps the legacy prompt EXACTLY: caller Instruction null, so the
    /// router sends the short pipeline instruction alone, with no register block and no ProofreadHe
    /// body. A failure here invalidates every precision/recall/fp number recorded for this gold file.
    /// </summary>
    [Fact]
    public async Task NonRegisterCase_ComposedPrompt_IsByteForByteTheLegacyShortInstruction()
    {
        var c = Case("clean-ms-01");
        Assert.Null(c.CharacterRegister);
        Assert.Null(ProofreadQualityTests.BuildGoldRequest(c).Instruction);

        var resolved = await ComposeAsync(c);

        var shortPipeline = new PromptFactory().GetPrompt(AiTaskType.Proofread, c.Language).Instruction;
        Assert.Equal(shortPipeline, resolved.Instruction);
        Assert.DoesNotContain("CHARACTER_REGISTER", resolved.Instruction);
    }

    [Fact]
    public void NoPreExistingGoldCase_HasAcquiredARegister()
    {
        var moved = LoadGold()
            .Where(c => !c.Id.StartsWith(AgreementPrefix, StringComparison.Ordinal))
            .Where(c => (c.CharacterRegister?.Length ?? 0) > 0)
            .Select(c => c.Id)
            .ToArray();

        Assert.True(moved.Length == 0,
            "These pre-agreement gold cases now carry a characterRegister, which moves them off the " +
            "short-prompt surface every historical number for this file was measured on: " +
            string.Join(", ", moved));
    }

    /// <summary>
    /// Runs the benchmark scorer's ForbiddenMatch over each recall entry's (expected fix x forbidden edit) pairs.
    /// Spans and replacements match substring-tolerantly, and Hebrew builds the feminine by suffixation
    /// (the masculine past IS a prefix of the feminine past), so a forbidden <c>suggested</c> can easily
    /// swallow the correct answer: the scorer would then pull the CORRECT correction out as overreach
    /// before recall matching, and the entry would score 0 recall however well the model did.
    /// </summary>
    [Fact]
    public void ForbiddenNearMissEntries_NeverMatchTheCorrectFix()
    {
        var recall = Bucket(NamePrefix).Concat(Bucket(RegisterPrefix)).ToArray();
        Assert.NotEmpty(recall);

        var collisions = new List<string>();
        foreach (var c in recall)
        {
            foreach (var e in c.ExpectedCorrections!)
            foreach (var f in c.ForbiddenCorrections ?? Array.Empty<ProofreadCorrection>())
            {
                if (ProofreadQualityTests.ForbiddenMatch(
                        ProofreadQualityTests.NormalizeForMatch(e.Original),
                        ProofreadQualityTests.NormalizeForMatch(e.Suggested),
                        ProofreadQualityTests.NormalizeForMatch(f.Original),
                        ProofreadQualityTests.NormalizeForMatch(f.Suggested)))
                {
                    collisions.Add($"{c.Id}: correct fix [{e.Original} -> {e.Suggested}] trips forbidden " +
                                   $"[{f.Original} -> {f.Suggested}]");
                }
            }
        }

        Assert.True(collisions.Count == 0,
            "A forbidden entry swallows the CORRECT fix, so the case can never score recall:\n  " +
            string.Join("\n  ", collisions));
    }

    /// <summary>
    /// Non-vacuity for the test above, which a misplaced forbidden passes for free (ForbiddenMatch is false
    /// when the origin spans do not align). For each (expected fix, near-miss forbidden) pair overlapping
    /// in the input, paired by <see cref="SpansOverlapInInput"/> rather than ForbiddenMatch's own origin
    /// test, the expected span rewritten to the forbidden form must trip ForbiddenMatch. Only the origin
    /// test can fail here; placeholders and per-fix coverage are the jobs of
    /// <see cref="NearMissForbiddenSuggestions_MeetTheNecessaryConditionsForAPlausibleWrongForm"/> and
    /// <see cref="AssertEveryExpectedFixCarriesANearMissGuard"/>.
    /// </summary>
    [Fact]
    public void ForbiddenNearMissEntries_DoTripOnAWrongFormEditAtTheRightSpan()
    {
        var recall = Bucket(NamePrefix).Concat(Bucket(RegisterPrefix)).ToArray();
        Assert.NotEmpty(recall);

        var silent = new List<string>();
        var pairs = 0;
        var casesWithAPair = 0;

        foreach (var c in recall)
        {
            // Only the near-miss shape: a forbidden with a NON-EMPTY suggested names a specific wrong
            // form. An empty suggested is the other guard shape ("do not touch this span at all"), which
            // is authored on a DIFFERENT span from the erroneous one and trips on any edit by definition.
            var nearMiss = (c.ForbiddenCorrections ?? Array.Empty<ProofreadCorrection>())
                .Where(f => !string.IsNullOrWhiteSpace(f.Suggested))
                .ToArray();

            var casePairs = 0;
            foreach (var e in c.ExpectedCorrections!)
            foreach (var f in nearMiss)
            {
                if (!SpansOverlapInInput(c.Input, e.Original, f.Original))
                    continue; // a guard on some other span, not this fix's near miss

                casePairs++;
                pairs++;

                // The correction a near-missing model emits: it found the erroneous span the gold names,
                // and wrote the plausible WRONG form the gold names instead of the right one.
                var tripped = ProofreadQualityTests.ForbiddenMatch(
                    ProofreadQualityTests.NormalizeForMatch(e.Original),
                    ProofreadQualityTests.NormalizeForMatch(f.Suggested),
                    ProofreadQualityTests.NormalizeForMatch(f.Original),
                    ProofreadQualityTests.NormalizeForMatch(f.Suggested));
                if (!tripped)
                    silent.Add($"{c.Id}: a model editing [{e.Original}] into the wrong form [{f.Suggested}] " +
                               $"is NOT caught by forbidden [{f.Original} -> {f.Suggested}], although that " +
                               "forbidden covers the same span of the input");
            }

            if (casePairs > 0)
                casesWithAPair++;
        }

        Assert.True(silent.Count == 0,
            "A right-span/wrong-form edit slips past the near-miss guard that was authored for that span, " +
            "so the span-only recall matcher would credit it as a HIT:\n  " + string.Join("\n  ", silent));

        // Non-vacuity of THIS test: if no pair were selected, everything above would pass by iterating
        // nothing. (Per-EXPECTED-CORRECTION coverage belongs to
        // AssertEveryExpectedFixCarriesANearMissGuard, not to this floor.)
        Assert.True(pairs > 0, "no (expected fix, same-span forbidden) pair was exercised");
        Assert.True(casesWithAPair == recall.Length,
            $"only {casesWithAPair} of {recall.Length} recall entries contribute a near-miss pair at an " +
            "expected fix's own span, so the rest of the class is not exercised by this test at all");
    }

    /// <summary>
    /// True when two spans occupy OVERLAPPING character ranges of the same input. Both the spans and the
    /// input go through the scorer's NormalizeForMatch first, so vocalization and whitespace differences
    /// do not move the ranges. Deliberately positional, so "same span" does not borrow ForbiddenMatch's
    /// own containment test (see <see cref="ForbiddenNearMissEntries_DoTripOnAWrongFormEditAtTheRightSpan"/>).
    /// </summary>
    private static bool SpansOverlapInInput(string input, string a, string b)
    {
        var normalizedInput = ProofreadQualityTests.NormalizeForMatch(input);
        var rangesA = OccurrenceRanges(normalizedInput, ProofreadQualityTests.NormalizeForMatch(a));
        var rangesB = OccurrenceRanges(normalizedInput, ProofreadQualityTests.NormalizeForMatch(b));
        return rangesA.Any(x => rangesB.Any(y => x.Start < y.End && y.Start < x.End));
    }

    /// <summary>Every [start, end) range at which <paramref name="needle"/> occurs in <paramref name="haystack"/>.</summary>
    private static List<(int Start, int End)> OccurrenceRanges(string haystack, string needle)
    {
        var ranges = new List<(int Start, int End)>();
        if (needle.Length == 0) return ranges;

        var from = 0;
        while (from <= haystack.Length - needle.Length)
        {
            var at = haystack.IndexOf(needle, from, StringComparison.Ordinal);
            if (at < 0) break;
            ranges.Add((at, at + needle.Length));
            from = at + 1;
        }

        return ranges;
    }

    // ProofreadQualityTests.ForbiddenMatch aligns both endpoints substring-tolerantly, which holds only
    // under the span rules in TestData/README.md ("The forbidden-span rules"). The three tests below
    // enforce them over EVERY forbidden entry in proofread-gold.json, not the agree-* buckets alone, because
    // every case shares the matcher.

    /// <summary>
    /// Hebrew PROCLITICS: the conjunction/definite/prepositional letters (ו ה ב כ ל מ ש) that Hebrew
    /// writes attached to the FRONT of the following word. They are clitics, not separate words, so a
    /// gold span naming a word (<c>עתון</c>, <c>התקדם</c>) legitimately appears in the input inside the
    /// clitic-carrying orthographic token (<c>בעתון</c>, <c>והתקדם</c>). Only the LEFT edge tolerates
    /// them; the right edge does not, because Hebrew builds the feminine by SUFFIXATION and a right-edge
    /// substring match is exactly the <c>קם</c>-inside-<c>קמה</c> trap the near-miss design exists for.
    /// </summary>
    private const string HebrewProclitics = "והבכלמש";

    /// <summary>
    /// Every case in proofread-gold.json that declares a forbidden edit, with the NON-VACUITY FLOOR the three
    /// invariant tests share: each asserts "no offender was found", which an EMPTY population satisfies
    /// for free, and <c>LoadProofreadGold</c> returns an empty array rather than throwing when the JSON
    /// is missing from the output directory. Asserted once here, at the source.
    /// </summary>
    private static HebrewRegressionCase[] CasesDeclaringForbiddens()
    {
        var cases = LoadGold().Where(c => (c.ForbiddenCorrections?.Length ?? 0) > 0).ToArray();
        Assert.True(cases.Length > 0,
            "No gold case declares a forbiddenCorrections entry, so every forbidden-span invariant below " +
            "would pass by iterating nothing. Either the gold failed to load (LoadProofreadGold returns an " +
            "empty array for a missing TestData file) or the forbidden entries were removed.");
        return cases;
    }

    /// <summary>
    /// Every forbidden span is (1) PRESENT in its own input, since an absent span can never trip and
    /// guards nothing, and (2) a WORD at EVERY occurrence: an occurrence inside a longer word lets a
    /// legitimate correction of that word align ForbiddenMatch's origin test and be pulled out as
    /// overreach before recall matching. "Some occurrence is a word" would be unfalsifiable, since a word
    /// containing the span always contains an occurrence of it. A Hebrew proclitic may precede the span
    /// and nothing may follow it: see <see cref="HebrewProclitics"/>.
    /// </summary>
    [Fact]
    public void ForbiddenSpans_OccurAsAWordOfTheirOwnInput_AllowingOnlyAProcliticPrefix()
    {
        var offenders = new List<string>();
        var spansChecked = 0;
        foreach (var c in CasesDeclaringForbiddens())
        {
            spansChecked += c.ForbiddenCorrections!.Length;
            offenders.AddRange(NonWordAlignedForbiddens(c));
        }

        Assert.True(offenders.Count == 0,
            "A forbiddenCorrections entry does not name a WORD of its own case's input, so it either " +
            "measures nothing (absent) or aligns on a fragment of some other word (infix):\n  " +
            string.Join("\n  ", offenders));
        Assert.True(spansChecked > 0, "no forbidden span was checked");
    }

    /// <summary>Per-case worker, so a caller that already iterates one bucket can report locally.</summary>
    private static List<string> NonWordAlignedForbiddens(HebrewRegressionCase c)
    {
        var offenders = new List<string>();
        var input = ProofreadQualityTests.NormalizeForMatch(c.Input);

        foreach (var f in c.ForbiddenCorrections ?? Array.Empty<ProofreadCorrection>())
        {
            var span = ProofreadQualityTests.NormalizeForMatch(f.Original);
            if (span.Length == 0)
            {
                offenders.Add($"{c.Id}: a forbiddenCorrections entry has an EMPTY original");
                continue;
            }

            var occurrences = OccurrenceRanges(input, span);
            if (occurrences.Count == 0)
            {
                offenders.Add($"{c.Id}: forbidden original [{f.Original}] does not occur in this case's " +
                              "input at all, so no model output can ever trip it");
                continue;
            }

            foreach (var r in occurrences.Where(r => !IsWordAligned(input, r)))
            {
                offenders.Add($"{c.Id}: forbidden original [{f.Original}] occurs at index {r.Start} of the " +
                              $"normalized input as an infix of the longer word '{EnclosingWord(input, r)}' " +
                              "(it does not both start a word, allowing a Hebrew proclitic prefix, and end " +
                              "one). A legitimate correction of that word would align ForbiddenMatch's " +
                              "origin test and be scored as overreach");
            }
        }

        return offenders;
    }

    /// <summary>The maximal letter/digit run around <paramref name="range"/>, for the failure message.</summary>
    private static string EnclosingWord(string input, (int Start, int End) range)
    {
        var start = range.Start;
        while (start > 0 && char.IsLetterOrDigit(input[start - 1])) start--;
        var end = range.End;
        while (end < input.Length && char.IsLetterOrDigit(input[end])) end++;
        return input.Substring(start, end - start);
    }

    /// <summary>
    /// The direction the word-alignment test cannot reach: a forbidden span CONTAINING a word the input
    /// also uses elsewhere. A multi-word span cannot always avoid it (agree-preserve-04's
    /// <c>מצאתי אותה</c> contains <c>את</c>, which that input also uses as the object marker), and a
    /// non-empty <c>suggested</c> bounds it, since the replacement must align too. An EMPTY suggested trips
    /// on any replacement at an aligning span, so for those entries it is required. Positions come from
    /// <see cref="OccurrenceRanges"/>, so a word hugging punctuation is the same span, not a collision.
    /// </summary>
    [Fact]
    public void ForbiddenSpansThatForbidAnyEdit_DoNotContainAWordUsedElsewhereInTheInput()
    {
        var collisions = new List<string>();
        var spansChecked = 0;

        foreach (var c in CasesDeclaringForbiddens())
        {
            var input = ProofreadQualityTests.NormalizeForMatch(c.Input);
            var words = WordTokens(input);

            foreach (var f in c.ForbiddenCorrections!)
            {
                if (!string.IsNullOrWhiteSpace(f.Suggested)) continue; // the suggested endpoint bounds it
                var span = ProofreadQualityTests.NormalizeForMatch(f.Original);
                if (span.Length == 0) continue; // reported by the word-alignment test
                spansChecked++;
                var spanRanges = OccurrenceRanges(input, span);

                foreach (var w in words)
                {
                    if (w.Text == span) continue;
                    if (spanRanges.Any(r => w.Start < r.End && r.Start < w.End)) continue; // same span
                    if (!span.Contains(w.Text, StringComparison.Ordinal)) continue;

                    collisions.Add($"{c.Id}: forbidden span [{f.Original}] has an EMPTY suggested (it forbids " +
                                   $"ANY edit at its span) and contains the word '{w.Text}', which the input " +
                                   $"also uses at index {w.Start}. With no suggested endpoint to lock on, any " +
                                   "edit to that other word trips this entry and is scored as overreach.");
                }
            }
        }

        Assert.True(collisions.Count == 0,
            "SPAN DISTINCTIVENESS INVARIANT VIOLATED (see the remarks on ProofreadQualityTests." +
            "ForbiddenMatch). ForbiddenMatch aligns spans substring-tolerantly, so these entries can " +
            "fire on an edit made somewhere else in the same input:\n  " + string.Join("\n  ", collisions));
        // The pre-filter above skips every non-empty `suggested`, so "no collisions" is only meaningful
        // while the file still has empty-suggested forbiddens for it to look at.
        Assert.True(spansChecked > 0,
            "no forbidden entry with an EMPTY suggested was checked, so this invariant measured nothing");
    }

    /// <summary>
    /// A near-miss <c>suggested</c> must name a WRONG FORM, not just be non-empty: a Latin placeholder
    /// such as "zzz" passes every other guard here, because the trip test feeds that same string in as
    /// the model's output. Plausibility is not decidable, so this asserts NECESSARY, not sufficient,
    /// conditions: it differs from its own original (else it forbids a no-op; the present masculine of
    /// קם is קם), differs from the expected fix at the same span (else it forbids the right answer), and
    /// is in the script of the case's language (what catches a placeholder).
    /// </summary>
    [Fact]
    public void NearMissForbiddenSuggestions_MeetTheNecessaryConditionsForAPlausibleWrongForm()
    {
        var defects = new List<string>();
        var nearMissChecked = 0;

        foreach (var c in CasesDeclaringForbiddens())
        {
            var hebrew = c.Language?.StartsWith("he", StringComparison.OrdinalIgnoreCase) ?? false;

            foreach (var f in c.ForbiddenCorrections!)
            {
                // An EMPTY suggested is the other guard shape ("do not touch this span at all"), which
                // deliberately names no form; only the near-miss shape is in scope here.
                if (string.IsNullOrWhiteSpace(f.Suggested)) continue;

                nearMissChecked++;
                var suggested = ProofreadQualityTests.NormalizeForMatch(f.Suggested);
                var original = ProofreadQualityTests.NormalizeForMatch(f.Original);

                if (suggested == original)
                    defects.Add($"{c.Id}: forbidden [{f.Original} -> {f.Suggested}] forbids a NO-OP (its " +
                                "suggested equals its original), so it can never name a wrong form");

                if (hebrew && !suggested.Any(IsHebrewLetter))
                    defects.Add($"{c.Id}: forbidden suggested [{f.Suggested}] contains no Hebrew letter on " +
                                $"a '{c.Language}' case, so it cannot be a form the model would emit");

                if (hebrew && suggested.Any(ch => ch is >= 'A' and <= 'Z' or >= 'a' and <= 'z'))
                    defects.Add($"{c.Id}: forbidden suggested [{f.Suggested}] mixes Latin letters into a " +
                                $"'{c.Language}' case, which is the shape of a placeholder, not of a wrong form");

                foreach (var e in c.ExpectedCorrections ?? Array.Empty<ProofreadCorrection>())
                {
                    if (!SpansOverlapInInput(c.Input, e.Original, f.Original)) continue;
                    if (ProofreadQualityTests.NormalizeForMatch(e.Suggested) == suggested)
                        defects.Add($"{c.Id}: forbidden [{f.Original} -> {f.Suggested}] names the CORRECT " +
                                    $"fix at that span ([{e.Original} -> {e.Suggested}]), so it would score " +
                                    "the right answer as overreach");
                }
            }
        }

        Assert.True(defects.Count == 0,
            "A near-miss forbidden `suggested` fails a NECESSARY (not sufficient) condition for naming a " +
            "plausible wrong form. These checks cannot tell whether the form is one the model would really " +
            "produce; they only rule out the authoring accidents that make the guard vacuous:\n  " +
            string.Join("\n  ", defects));
        // Same floor as the sibling invariants: the pre-filter above skips every empty `suggested`, so
        // "no defects" says nothing unless at least one near-miss entry was actually inspected.
        Assert.True(nearMissChecked > 0, "no near-miss forbidden `suggested` was checked");
    }

    private static bool IsHebrewLetter(char ch) => ch is >= 'א' and <= 'ת';

    /// <summary>
    /// True when <paramref name="range"/> covers a whole word of <paramref name="input"/>: nothing may
    /// follow it inside the word, and nothing may precede it except <see cref="HebrewProclitics"/>
    /// (up to two, e.g. וב / כש), themselves at a word start.
    /// </summary>
    private static bool IsWordAligned(string input, (int Start, int End) range)
    {
        if (range.End < input.Length && char.IsLetterOrDigit(input[range.End]))
            return false;
        if (range.Start == 0 || !char.IsLetterOrDigit(input[range.Start - 1]))
            return true;

        for (var len = 1; len <= 2 && range.Start - len >= 0; len++)
        {
            var prefix = input.Substring(range.Start - len, len);
            if (!prefix.All(ch => HebrewProclitics.Contains(ch, StringComparison.Ordinal)))
                break;
            var before = range.Start - len;
            if (before == 0 || !char.IsLetterOrDigit(input[before - 1]))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Every maximal run of letter/digit characters, with its range. Punctuation (including the Hebrew
    /// gershayim ״ and geresh ׳) is a boundary, so a quoted word yields the word without its quote and a
    /// sentence-final word without its full stop.
    /// </summary>
    private static List<(string Text, int Start, int End)> WordTokens(string text)
    {
        var words = new List<(string Text, int Start, int End)>();
        var i = 0;
        while (i < text.Length)
        {
            if (!char.IsLetterOrDigit(text[i])) { i++; continue; }
            var start = i;
            while (i < text.Length && char.IsLetterOrDigit(text[i])) i++;
            words.Add((text.Substring(start, i - start), start, i));
        }

        return words;
    }

    // The gold holds cases on two prompt surfaces whose numbers are not comparable, so the live reports
    // (the single-model Fact and the bake-off table) split per surface and rank the Winner hint on the
    // short-only subset. They run only in the filter-excluded LanguageEngine namespace; the partition
    // and per-surface aggregation they rest on are the pure GoldPromptSurfaces, tested below.

    private const string EnglishGoldFile = "proofread-gold-en.json";

    /// <summary>
    /// The population on each side of the split today. A change here is not necessarily a bug, but it
    /// IS a change to the corpus every reported proofread number is scoped by, so it must be a decision.
    /// </summary>
    [Fact]
    public void PromptSurfaceSplit_OfTheHebrewGold_Partitions93ShortOnly_And23Production()
    {
        var cases = LoadGold();
        var shortOnly = GoldPromptSurfaces.OnSurface(cases, GoldPromptSurface.ShortPipelineOnly);
        var production = GoldPromptSurfaces.OnSurface(cases, GoldPromptSurface.ProductionLongPlusShort);

        Assert.Equal(116, cases.Length);
        Assert.Equal(93, shortOnly.Length);
        Assert.Equal(23, production.Length);
        // A partition, not two filters. No gold row can ride the chunked surface: SurfaceOf derives only
        // the two single-shot surfaces, and the chunked corpus is ChunkedAgreementFixtures.
        Assert.Empty(GoldPromptSurfaces.OnSurface(cases, GoldPromptSurface.ChunkedPerChunk));
        Assert.Equal(cases.Length, shortOnly.Length + production.Length);

        // The production side is the register-carrying population, asserted through the register the
        // surface is DERIVED from; the last line pins that it coincides with the agreement class, so a
        // register-carrying case with another id prefix fails loudly.
        Assert.All(production, c => Assert.True((c.CharacterRegister?.Length ?? 0) > 0));
        Assert.All(shortOnly, c => Assert.True((c.CharacterRegister?.Length ?? 0) == 0));
        Assert.Equal(Bucket(AgreementPrefix).Length, production.Length);
    }

    /// <summary>
    /// The partition scopes reported numbers by the prompt each case was sent on, so it must agree case
    /// for case with the REQUEST BUILDER. This calls both real functions rather than restating either
    /// condition, which would keep passing after the builder changed. It also runs a synthetic probe:
    /// in the gold, the register-carrying cases are exactly the <c>agree-*</c> ids, so a partition keyed on
    /// the id prefix would agree on every real case. <see cref="DerivationProbeCases"/> holds the id axis
    /// and the register axis apart.
    /// </summary>
    [Fact]
    public void PromptSurfacePredicate_AgreesWithBuildGoldRequest_ForEveryGoldCase()
    {
        var disagreements = new List<string>();
        var checkedCases = 0;

        var corpora = new (string Source, HebrewRegressionCase[] Cases)[]
        {
            ("proofread-gold.json", ProofreadQualityTests.LoadProofreadGold()),
            (EnglishGoldFile, ProofreadQualityTests.LoadProofreadGold(EnglishGoldFile)),
            ("synthetic derivation probe", DerivationProbeCases())
        };

        foreach (var (source, cases) in corpora)
        {
            Assert.NotEmpty(cases);
            foreach (var c in cases)
            {
                checkedCases++;
                var surface = GoldPromptSurfaces.SurfaceOf(c);
                var instruction = ProofreadQualityTests.BuildGoldRequest(c).Instruction;

                var partitionSaysProduction = surface == GoldPromptSurface.ProductionLongPlusShort;
                var builderSendsProduction = instruction is not null;
                if (partitionSaysProduction != builderSendsProduction)
                {
                    disagreements.Add(
                        $"{source}/{c.Id}: GoldPromptSurfaces.SurfaceOf says {surface}, but " +
                        $"BuildGoldRequest.Instruction is {(builderSendsProduction ? "NON-NULL (production long+short)" : "NULL (short pipeline alone)")}");
                }
            }
        }

        Assert.True(checkedCases > 0, "no gold cases were checked");
        Assert.True(disagreements.Count == 0,
            "The prompt-surface partition predicate has DRIFTED from ProofreadQualityTests.BuildGoldRequest, " +
            "so the per-surface aggregates would be scoped by a corpus that is not the one the model was " +
            "actually prompted with. Predicate disagreements:\n  " + string.Join("\n  ", disagreements));
    }

    /// <summary>
    /// Two cases the real gold cannot currently supply, because register-carrying and `agree-*`-named
    /// coincide there: they hold the id axis and the register axis apart so the drift check measures the
    /// DERIVATION rather than today's population. Both are fed to the real BuildGoldRequest.
    /// </summary>
    private static HebrewRegressionCase[] DerivationProbeCases() => new[]
    {
        new HebrewRegressionCase
        {
            // A future register-carrying case outside the agree-* prefix: production surface.
            Id = "probe-registered-case-outside-the-agree-prefix",
            Input = "טקסט בדיקה.",
            Language = "he-IL",
            CharacterRegister = new[]
            {
                new Pagedraft.Api.Models.CharacterRegisterEntry { Name = "נעמי", Gender = "female" }
            }
        },
        new HebrewRegressionCase
        {
            // An agree-*-named case with no register: short-pipeline-only surface.
            Id = "agree-probe-without-a-register",
            Input = "טקסט בדיקה.",
            Language = "he-IL",
            CharacterRegister = null
        }
    };

    /// <summary>
    /// The per-subset aggregation partitions ONE scored pass: each of the THREE surfaces sums only its
    /// own cases, and the mixed ALL block sums everything, so no second (GPU-costing) scoring pass per
    /// subset is needed. The chunked record must land in its own bucket, not only in <c>All</c>.
    /// </summary>
    [Fact]
    public void PerSurfaceAggregation_SumsEachSurfaceSeparately_AndAllIsTheWholeSet()
    {
        var records = new[]
        {
            Record("short-a", GoldPromptSurface.ShortPipelineOnly, expected: 2, produced: 3, matched: 1),
            Record("short-b", GoldPromptSurface.ShortPipelineOnly, expected: 4, produced: 4, matched: 3),
            Record("prod-a", GoldPromptSurface.ProductionLongPlusShort, expected: 10, produced: 5, matched: 5),
            Record("chunked-a", GoldPromptSurface.ChunkedPerChunk, expected: 8, produced: 2, matched: 2)
        };

        var split = GoldPromptSurfaces.Split(records);

        Assert.Equal(2, split.ShortOnlyCases);
        Assert.Equal(1, split.ProductionCases);
        Assert.Equal(1, split.ChunkedCases);
        Assert.Equal(4, split.AllCases);
        Assert.Equal(3, split.PopulatedSurfaces);
        Assert.False(split.IsSingleSurface);

        // A PARTITION: the three per-surface case counts sum to the whole, so no record can be counted
        // twice and none can fall out of every bucket.
        Assert.Equal(split.AllCases, split.ShortOnlyCases + split.ProductionCases + split.ChunkedCases);

        Assert.Equal(6, split.ShortOnly.TotalExpected);
        Assert.Equal(4, split.ShortOnly.TotalMatched);
        Assert.Equal(10, split.Production.TotalExpected);
        Assert.Equal(5, split.Production.TotalMatched);
        Assert.Equal(8, split.Chunked.TotalExpected);
        Assert.Equal(2, split.Chunked.TotalMatched);
        Assert.Equal(24, split.All.TotalExpected);
        Assert.Equal(11, split.All.TotalMatched);

        // The blended figure really is a blend: none of the three subsets' recall.
        Assert.Equal(4.0 / 6, split.ShortOnly.Recall, 6);
        Assert.Equal(0.5, split.Production.Recall, 6);
        Assert.Equal(0.25, split.Chunked.Recall, 6);
        Assert.Equal(11.0 / 24, split.All.Recall, 6);

        // ...and the indexed accessor agrees with the named properties, so a report that LOOPS over
        // GoldPromptSurfaces.AllSurfaces reads the same numbers as one that branches.
        foreach (var (surface, expectedCases) in new[]
                 {
                     (GoldPromptSurface.ShortPipelineOnly, split.ShortOnlyCases),
                     (GoldPromptSurface.ProductionLongPlusShort, split.ProductionCases),
                     (GoldPromptSurface.ChunkedPerChunk, split.ChunkedCases)
                 })
        {
            Assert.Equal(expectedCases, split.On(surface).Cases);
        }
    }

    /// <summary>
    /// A record on no bucketed surface would still be summed into <c>All</c>, so the mixed block grows
    /// while every per-surface block stays put: a corpus change looking like a model change. <c>Split</c>
    /// therefore THROWS and names the offender. Two shapes reach it: an out-of-range cast value, driven
    /// through the real <c>Split</c>, and a declared member with no bucket, which no real member reaches
    /// today, so it is driven through <c>GoldPromptSurfaces.OrphanLabels</c> with a bucket set omitting
    /// <c>ChunkedPerChunk</c>. The offenders must come from the bucket set, not <c>AllSurfaces</c>, or a
    /// declared member is dropped. The closing loop ties every declared surface to a real bucket.
    /// </summary>
    [Fact]
    public void ARecordOnNoKnownSurface_ThrowsFromTheSplit_RatherThanLandingOnlyInTheMixedBlock()
    {
        var unknown = (GoldPromptSurface)999;
        Assert.DoesNotContain(unknown, GoldPromptSurfaces.AllSurfaces);

        // Scenario 1: an OUT-OF-RANGE cast value, in neither AllSurfaces nor the bucket set, so it
        // cannot tell the two offender derivations apart; scenario 2 can.
        var ex = Assert.Throws<InvalidOperationException>(() => GoldPromptSurfaces.Split(new[]
        {
            Record("short-a", GoldPromptSurface.ShortPipelineOnly, expected: 1, produced: 1, matched: 1),
            Record("orphan", unknown, expected: 1, produced: 1, matched: 1)
        }));
        Assert.Contains("orphan", ex.Message, StringComparison.Ordinal);

        // The offender list itself must name the record, not just "some throw happened".
        var offendersLabel = "Offenders: ";
        var offendersIndex = ex.Message.IndexOf(offendersLabel, StringComparison.Ordinal);
        Assert.True(offendersIndex >= 0, "Expected the exception message to contain an 'Offenders: ' section.");
        var offendersPortion = ex.Message[(offendersIndex + offendersLabel.Length)..];
        Assert.NotEmpty(offendersPortion);
        Assert.Contains("orphan", offendersPortion, StringComparison.Ordinal);

        // NON-VACUITY for the throw: the SAME call shape with a known surface does not throw, so what
        // the assertion above caught is the orphan and not the call itself.
        var ok = GoldPromptSurfaces.Split(new[]
        {
            Record("short-a", GoldPromptSurface.ShortPipelineOnly, expected: 1, produced: 1, matched: 1),
            Record("chunked-a", GoldPromptSurface.ChunkedPerChunk, expected: 1, produced: 1, matched: 1)
        });
        Assert.Equal(2, ok.AllCases);

        // Scenario 2: a DECLARED member with no bucket, probed through OrphanLabels' bucket-set
        // parameter. Never widen AllSurfaces for one call instead: xUnit runs test classes in parallel
        // and other classes read AllSurfaces, so even a try/finally window fails them.
        var narrowedBuckets = new HashSet<GoldPromptSurface>
        {
            GoldPromptSurface.ShortPipelineOnly,
            GoldPromptSurface.ProductionLongPlusShort
        };
        Assert.Contains(GoldPromptSurface.ChunkedPerChunk, GoldPromptSurfaces.AllSurfaces);
        Assert.DoesNotContain(GoldPromptSurface.ChunkedPerChunk, narrowedBuckets);

        var declaredButUnbucketedRecords = new[]
        {
            Record("short-a", GoldPromptSurface.ShortPipelineOnly, expected: 1, produced: 1, matched: 1),
            Record("orphan-declared", GoldPromptSurface.ChunkedPerChunk, expected: 1, produced: 1, matched: 1)
        };

        // A derivation keyed on AllSurfaces instead of the bucket set returns this EMPTY, because
        // ChunkedPerChunk IS declared.
        var declaredOffenders = GoldPromptSurfaces.OrphanLabels(declaredButUnbucketedRecords, narrowedBuckets);
        Assert.NotEmpty(declaredOffenders);
        Assert.Contains(declaredOffenders, o => o.StartsWith("orphan-declared", StringComparison.Ordinal));
        Assert.DoesNotContain(declaredOffenders, o => o.StartsWith("short-a", StringComparison.Ordinal));

        // NON-VACUITY for scenario 2: the SAME records against the FULL bucket set yield no offender at
        // all, so what was named above is the unbucketed surface and not every record indiscriminately.
        Assert.Empty(GoldPromptSurfaces.OrphanLabels(
            declaredButUnbucketedRecords, GoldPromptSurfaces.AllSurfaces.ToHashSet()));

        // Every DECLARED surface really is bucketed by the REAL Split (this is what breaks when a fourth
        // enum member is added without a bucket, and it is what ties scenario 2's derivation-level probe
        // back to the method under test).
        foreach (var surface in GoldPromptSurfaces.AllSurfaces)
        {
            var single = GoldPromptSurfaces.Split(new[]
            {
                Record("probe", surface, expected: 1, produced: 1, matched: 1)
            });
            Assert.Equal(1, single.AllCases);
            Assert.Equal(1, single.PopulatedSurfaces);
            Assert.Equal(1, single.On(surface).Cases);
        }
    }

    /// <summary>
    /// Degenerate path 1: a run whose scored set is EMPTY (every model errored, or an id subset selected
    /// nothing). Must aggregate to all-zero with no divide-by-zero, so the report can skip the block
    /// instead of printing NaN.
    /// </summary>
    [Fact]
    public void PerSurfaceAggregation_OfAnEmptyRun_IsAllZero_AndNeverNaN()
    {
        var split = GoldPromptSurfaces.Split(Array.Empty<GoldCaseScore>());

        Assert.Equal(0, split.AllCases);
        Assert.Equal(0, split.ShortOnlyCases);
        Assert.Equal(0, split.ProductionCases);
        Assert.Equal(0, split.ChunkedCases);
        Assert.Equal(0, split.PopulatedSurfaces);
        Assert.True(split.IsSingleSurface);

        foreach (var score in new[] { split.ShortOnly, split.Production, split.Chunked, split.All })
        {
            AssertRatesAreFinite(score);
            Assert.Equal(0, score.TotalExpected);
            Assert.Equal("n/a", score.PrecisionDisplay("P1"));
        }
    }

    /// <summary>
    /// Degenerate path 2: a single-surface run. Either half of the gold can be selected alone by
    /// PROOFREAD_BAKEOFF_CASE_IDS, so BOTH one-sided shapes must be honest, not just the register-less
    /// one the English gold produces.
    /// </summary>
    [Fact]
    public void PerSurfaceAggregation_OfASingleSurfaceRun_LeavesTheOtherSubsetEmptyAndFinite()
    {
        var registerOnly = Bucket(AgreementPrefix).Select(ScoredRecordFor).ToArray();
        var registerLessOnly = LoadGold()
            .Where(c => GoldPromptSurfaces.SurfaceOf(c) == GoldPromptSurface.ShortPipelineOnly)
            .Select(ScoredRecordFor)
            .ToArray();

        // Non-vacuity floor: an EMPTY subset satisfies every "the other side is 0" assertion below for
        // free, and both subsets are read from the gold file, which loads to an empty array rather than
        // throwing when it is missing from the output directory.
        Assert.NotEmpty(registerOnly);
        Assert.NotEmpty(registerLessOnly);

        var productionSplit = GoldPromptSurfaces.Split(registerOnly);
        Assert.Equal(0, productionSplit.ShortOnlyCases);
        Assert.Equal(0, productionSplit.ChunkedCases);
        Assert.Equal(registerOnly.Length, productionSplit.ProductionCases);
        Assert.True(productionSplit.IsSingleSurface);
        AssertRatesAreFinite(productionSplit.ShortOnly);
        AssertRatesAreFinite(productionSplit.Production);
        AssertRatesAreFinite(productionSplit.Chunked);
        AssertRatesAreFinite(productionSplit.All);

        var shortSplit = GoldPromptSurfaces.Split(registerLessOnly);
        Assert.Equal(0, shortSplit.ProductionCases);
        Assert.Equal(0, shortSplit.ChunkedCases);
        Assert.Equal(registerLessOnly.Length, shortSplit.ShortOnlyCases);
        Assert.True(shortSplit.IsSingleSurface);
        AssertRatesAreFinite(shortSplit.ShortOnly);
        AssertRatesAreFinite(shortSplit.Production);
        AssertRatesAreFinite(shortSplit.Chunked);
        AssertRatesAreFinite(shortSplit.All);
    }

    /// <summary>
    /// Degenerate path 3: PROOFREAD_BAKEOFF_GOLD=proofread-gold-en.json. NO case in the English gold
    /// carries a register, so that whole run is short-pipeline-only and the report must degrade to a
    /// single honest block rather than printing an empty "production" one.
    /// </summary>
    [Fact]
    public void EnglishGold_RidesOneSurfaceOnly_AndItsSplitIsFinite()
    {
        var english = ProofreadQualityTests.LoadProofreadGold(EnglishGoldFile);
        Assert.NotEmpty(english);
        Assert.Empty(GoldPromptSurfaces.OnSurface(english, GoldPromptSurface.ProductionLongPlusShort));

        var split = GoldPromptSurfaces.Split(english.Select(ScoredRecordFor).ToArray());
        Assert.Equal(english.Length, split.ShortOnlyCases);
        Assert.Equal(0, split.ProductionCases);
        Assert.Equal(0, split.ChunkedCases);
        Assert.True(split.IsSingleSurface);
        Assert.Equal("n/a", split.Production.PrecisionDisplay("P1"));
        Assert.Equal("n/a", split.Chunked.PrecisionDisplay("P1"));
        foreach (var score in new[] { split.ShortOnly, split.Production, split.Chunked, split.All })
            AssertRatesAreFinite(score);
    }

    /// <summary>A model-free stand-in for one scored case: the surface is real, the metrics are zero.</summary>
    private static GoldCaseScore ScoredRecordFor(HebrewRegressionCase c) =>
        Record(c.Id, GoldPromptSurfaces.SurfaceOf(c), expected: 0, produced: 0, matched: 0);

    private static GoldCaseScore Record(string id, GoldPromptSurface surface, int expected, int produced, int matched) =>
        new(id, surface, expected, produced, matched,
            NoChangeCase: false, NoChangeWithCorrection: false, Errored: false,
            InputTokens: 0, OutputTokens: 0,
            OverreachEdits: 0, DeclaresForbidden: false, OverreachHit: false);

    private static void AssertRatesAreFinite(ModelScore score)
    {
        foreach (var (name, value) in new[]
                 {
                     ("precision", score.Precision),
                     ("recall", score.Recall),
                     ("false-positive rate", score.FalsePositiveRate),
                     ("overreach rate", score.OverreachRate),
                     ("f0.5", score.F0Point5)
                 })
        {
            Assert.False(double.IsNaN(value), $"{name} is NaN (a divide-by-zero on an empty subset)");
            Assert.False(double.IsInfinity(value), $"{name} is infinite");
        }
    }
}
