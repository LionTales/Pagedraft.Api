using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Pagedraft.Api.Services.Analysis;
using Pagedraft.Api.Tests.LanguageEngine;
using Xunit;

namespace Pagedraft.Api.Tests;

/// <summary>
/// Deterministic checks (no model, no GPU, no opt-in) of the seeding behind the live d6 preservation gate
/// (<c>OutputQualityDiagnostic.MeasureLegitimateTermPreservation_LocalVsCloud</c>) and the d5 cleaning run.
/// Those runs take their per-book entity sets from the real <see cref="BookEntityProvider"/> over a real
/// DbContext (<see cref="PreservationFixtureBooks"/>), so the seeding is load-bearing: if a chapter's prose
/// stops carrying a name in the right script and case, or the harvest regresses, the live run silently stops
/// exercising the entity lever. These tests make that a red test in seconds instead of a GPU run that still
/// passes.
/// </summary>
public class BookEntityFixtureSeedTests
{
    [Fact]
    public async Task HebrewNativeBook_HarvestsEveryLatinNameTheFixtureDependsOn()
    {
        using var fixtureBooks = await PreservationFixtureBooks.CreateAsync();
        var entities = await fixtureBooks.HebrewBookEntitiesAsync();

        foreach (var name in PreservationFixtureBooks.HebrewBookLatinNames)
        {
            Assert.True(entities.Contains(name),
                $"The REAL BookEntityProvider did not harvest '{name}' from the Hebrew-native book's manuscript. " +
                "The d6 preservation gate's entity lever is only exercised if the provider actually produces these " +
                "(the harvest needs a TITLE-CASE Latin token that recurs across >= 2 chapters OR appears " +
                "mid-sentence at least once — check the seeded chapter prose in PreservationFixtureBooks).");
        }
    }

    [Fact]
    public async Task HebrewNativeBook_ManuscriptTokensAreCaseSensitive_SoALowercaseLeakIsNotSpared()
    {
        // The two-tier contract through the fixture's own seeding: the harvested surface form is spared, its
        // lowercase form is not, because a vocabulary leak is lowercase.
        using var fixtureBooks = await PreservationFixtureBooks.CreateAsync();
        var entities = await fixtureBooks.HebrewBookEntitiesAsync();

        Assert.True(entities.Contains("Paris"));
        Assert.False(entities.Contains("paris"));

        var set = Assert.IsType<BookEntitySet>(entities);
        Assert.Contains("Paris", set.ManuscriptTokens);
    }

    [Fact]
    public async Task HebrewNativeBook_DoesNotHarvestParticlesOrAcronyms()
    {
        // Two deliberate non-harvests. Lowercase particles (van/da/de) are not Title-Case, so the scan skips
        // them and classifier rule (8) owns them; harvesting them would mask whether that rule works. ALL-CAPS
        // acronyms (NASA/PDF) cannot enter the set from the prose either; classifier rule (6) gates them.
        using var fixtureBooks = await PreservationFixtureBooks.CreateAsync();
        var entities = await fixtureBooks.HebrewBookEntitiesAsync();

        foreach (var particle in PreservationFixtureBooks.HebrewBookParticles)
        {
            Assert.False(entities.Contains(particle), $"'{particle}' must not be harvested as a standalone entity.");
        }

        foreach (var acronym in PreservationFixtureBooks.HebrewBookNonHarvestableAcronyms)
        {
            Assert.False(entities.Contains(acronym),
                $"'{acronym}' is ALL-CAPS: the manuscript scan takes only Title-Case tokens, so it is NOT " +
                "harvestable. If this ever starts passing, the harvest shape changed — re-check the recall side.");
        }
    }

    // The LATIN-native book: Hebrew has no letter case, so the book's entity set is the only lever that can
    // spare a Hebrew run.

    [Fact]
    public async Task LatinNativeBook_HarvestsEveryHebrewNameTheFixtureDependsOn_InTheRightTier()
    {
        using var fixtureBooks = await PreservationFixtureBooks.CreateAsync();
        var entities = await fixtureBooks.EnglishBookEntitiesAsync();

        foreach (var name in PreservationFixtureBooks.EnglishBookHebrewNames)
        {
            Assert.True(entities.Contains(name),
                $"The REAL BookEntityProvider did not harvest '{name}' from the Latin-native book. Hebrew has no " +
                "letter case, so this entity set is the ONLY lever that can spare a Hebrew run in an English book " +
                "— without it the d6 hebrew-in-english cases reach the repair model.");
        }

        var set = Assert.IsType<BookEntitySet>(entities);

        // The characters come from the stored CharacterAnalysis, so they land in the case-INSENSITIVE
        // declared tier.
        foreach (var declared in PreservationFixtureBooks.EnglishBookDeclaredNames)
        {
            Assert.Contains(declared, set.DeclaredNames);
        }

        // A place has no declared source: it can only arrive through the manuscript's cross-chapter recurrence
        // rule, the case-SENSITIVE tier.
        foreach (var manuscriptOnly in PreservationFixtureBooks.EnglishBookManuscriptOnlyNames)
        {
            Assert.Contains(manuscriptOnly, set.ManuscriptTokens);
            Assert.DoesNotContain(manuscriptOnly, set.DeclaredNames);
        }
    }

    [Fact]
    public async Task EveryLegitCase_IsDeterministicallyGated_WithTheRealProviderSet()
    {
        // With the shipped gate and the real provider's entity set, no legitimate value reaches the repair
        // model. A case that starts reaching it is a precision regression, caught here rather than in a GPU run.
        using var fixtureBooks = await PreservationFixtureBooks.CreateAsync();

        foreach (var c in PreservationFixtureBooks.Cases)
        {
            var entities = await fixtureBooks.EntitiesForAsync(c);
            var gate = PreservationFixtureBooks.AttributeGate(c, entities);

            Assert.False(gate.ReachesModel,
                $"[{c.Cls}] '{c.Token}' now reaches the repair model ({gate.RepairRuns} run(s)) — it used to be " +
                $"deterministically gated. Expected gate: {c.Note}.");
        }
    }

    [Fact]
    public async Task EveryCaseThatRequiresAnEntity_IsGatedByAnEntityTheProviderActuallyHarvested()
    {
        // A GatingEntity case is spared only by the per-book entity lever, so the real provider must have
        // HARVESTED that entity, and it must be LOAD-BEARING (REPAIR without it, LEAVE with it).
        using var fixtureBooks = await PreservationFixtureBooks.CreateAsync();

        var required = PreservationFixtureBooks.Cases.Where(c => c.GatingEntity is not null).ToList();
        Assert.NotEmpty(required); // the fixture must keep exercising the entity lever at all

        foreach (var c in required)
        {
            var entities = await fixtureBooks.EntitiesForAsync(c);
            var gate = PreservationFixtureBooks.AttributeGate(c, entities);

            Assert.False(gate.RequiredEntityMissing,
                $"FINDING: [{c.Cls}] '{c.Token}' requires the book-entity '{c.GatingEntity}', which the REAL " +
                "BookEntityProvider did NOT produce. The case can only pass with a hand-fed entity.");

            Assert.True(gate.EntityLoadBearing,
                $"[{c.Cls}] '{c.Token}' is no longer gated BY THE ENTITY SET (it is spared by some classifier " +
                "rule instead), so this case no longer exercises BookEntityProvider — a provider regression " +
                "would go unnoticed here.");

            Assert.Contains(c.GatingEntity!, gate.EntitySparedRuns);
        }
    }

    [Fact]
    public async Task WithoutTheProviderSet_TheHebrewInEnglishCasesReachTheModel()
    {
        // REVERT-VERIFY twin of the test above: without the entity set, every case with a GatingEntity sends
        // that entity to the repair model, so the entity lever, not another rule, is what spares it.
        using var fixtureBooks = await PreservationFixtureBooks.CreateAsync();

        foreach (var c in PreservationFixtureBooks.Cases.Where(x => x.GatingEntity is not null))
        {
            var runs = LatinInHebrewContentDetector.DetectForeignRuns(c.Value, c.Expected);
            var withoutEntities = ForeignRunClassifier.RunsToRepair(runs, c.Value, c.Expected, null);

            Assert.NotEmpty(withoutEntities);
            Assert.Contains(withoutEntities, r => r.Text == c.GatingEntity);
        }
    }

    // The ADVERSARIAL book: one capitalized `Confusion` in the manuscript harvests the token, and matched
    // case-insensitively it would spare every lowercase `confusion` leak; BookEntitySet matches harvested tokens
    // case-SENSITIVELY. (1) the harvest fires; (2) the lowercase leaks still classify REPAIR through the real
    // provider set; (3) the case-insensitive match does eat them, so (2) is not vacuous.

    [Fact]
    public async Task AdversarialBook_HarvestsTheCapitalizedLeakWords_AsManuscriptTierEntities()
    {
        using var fixtureBooks = await PreservationFixtureBooks.CreateAsync();
        var entities = await fixtureBooks.AdversarialBookEntitiesAsync();
        var set = Assert.IsType<BookEntitySet>(entities);

        foreach (var word in PreservationFixtureBooks.AdversarialHarvestedLeakWords)
        {
            Assert.True(entities.Contains(word),
                $"The REAL BookEntityProvider did not harvest '{word}' from the adversarial book's epigraph. " +
                "Without it the d5 ARM B is NOT adversarial and proves nothing about the entity lever — the " +
                "harvest needs a TITLE-CASE Latin token appearing mid-sentence at least once (the epigraph in " +
                "PreservationFixtureBooks.SeedAdversarialLeakBook).");

            Assert.Contains(word, set.ManuscriptTokens);   // inferred from prose => case-SENSITIVE tier
            Assert.DoesNotContain(word, set.DeclaredNames); // NOT declared by any stored analysis
        }
    }

    [Fact]
    public async Task AdversarialBook_HarvestedLeakWords_StillRepairInTheirLowercaseLeakProse()
    {
        // The manuscript tier's case-sensitivity, end to end through the real provider with no model call: the
        // book harvests `Confusion` / `Nostalgia` / `Catharsis` (test above), yet every lowercase leak in the
        // d5 prose, those three included, must still be classified REPAIR.
        using var fixtureBooks = await PreservationFixtureBooks.CreateAsync();
        var entities = await fixtureBooks.AdversarialBookEntitiesAsync();

        foreach (var leak in PreservationFixtureBooks.LeakCases)
        {
            var runs = LatinInHebrewContentDetector.DetectForeignRuns(leak.Value, ExpectedScript.Hebrew);
            var repairRuns = ForeignRunClassifier.RunsToRepair(runs, leak.Value, ExpectedScript.Hebrew, entities);

            Assert.True(repairRuns.Count > 0,
                $"[{leak.Label}] the leak '{leak.Leak}' is classified LEAVE with the adversarial book's REAL entity " +
                "set — the per-book entity lever is EATING A REAL LEAK. This is the be-c04 recall regression " +
                "(a capitalized manuscript occurrence sparing the lowercase leak); the manuscript tier must match " +
                "CASE-SENSITIVELY. The d5 GPU run would measure a gate that is already broken.");

            Assert.Contains(repairRuns, r => r.Text == leak.Leak);
        }
    }

    [Fact]
    public async Task AdversarialBook_IsGenuinelyAdversarial_CaseInsensitiveMatchingWouldEatTheLeaks()
    {
        // NON-VACUITY for the test above. Match the same harvested tokens through a plain case-INSENSITIVE set
        // (how the classifier matches any set that is not a BookEntitySet) and the three leak words that are
        // also d5 seeds flip to LEAVE: the fixture bites, and the case-SENSITIVE manuscript tier disarms it.
        using var fixtureBooks = await PreservationFixtureBooks.CreateAsync();
        var entities = await fixtureBooks.AdversarialBookEntitiesAsync();

        var caseInsensitive = new HashSet<string>(entities, StringComparer.OrdinalIgnoreCase);

        var eaten = new List<string>();
        foreach (var leak in PreservationFixtureBooks.LeakCases)
        {
            var runs = LatinInHebrewContentDetector.DetectForeignRuns(leak.Value, ExpectedScript.Hebrew);
            var repairRuns = ForeignRunClassifier.RunsToRepair(runs, leak.Value, ExpectedScript.Hebrew, caseInsensitive);
            if (repairRuns.Count == 0)
            {
                eaten.Add(leak.Leak);
            }
        }

        // confusion / nostalgia / catharsis: the three harvested words that are also d5 leak seeds.
        foreach (var word in PreservationFixtureBooks.AdversarialLeakWordsThatAreD5Seeds)
        {
            Assert.Contains(word.ToLowerInvariant(), eaten);
        }

        Assert.Equal(PreservationFixtureBooks.AdversarialLeakWordsThatAreD5Seeds.Count, eaten.Count);
    }

    [Fact]
    public async Task AcronymAndParticleCases_AreGatedByAClassifierRule_NotByTheEntitySet()
    {
        // NASA / PDF / van / da / de and the three multi-particle shapes are spared by classifier rules (ALL-CAPS,
        // the name-span walk), not by the entity lever; the provider cannot even produce NASA / PDF. This keeps
        // anyone from widening the harvest to acronyms in the belief that the gate depends on it.
        using var fixtureBooks = await PreservationFixtureBooks.CreateAsync();
        var entities = await fixtureBooks.HebrewBookEntitiesAsync();

        foreach (var c in PreservationFixtureBooks.Cases.Where(x =>
                     x.Cls is "acronym" or "proper-noun (lowercase particle)"
                     || PreservationFixtureBooks.MultiParticleClasses.Contains(x.Cls)))
        {
            var gate = PreservationFixtureBooks.AttributeGate(c, entities);

            Assert.False(gate.ReachesModel);
            Assert.False(gate.EntityLoadBearing,
                $"[{c.Cls}] '{c.Token}' is being spared by the ENTITY SET; it is supposed to be spared by a " +
                "classifier rule, and letting the entity set mask that would hide a rule regression.");
        }
    }

    // The multi-particle name spans (`The Lord of the Rings`, `Mies van der Rohe`, `Charles de la Rue`): two
    // ADJACENT lowercase particles must not disqualify each other, or both reach the repair model, which
    // splices Hebrew into the name and re-detect reads that as a clean repair (fewer Latin runs). Only
    // classifier rule (8)'s name-span walk gates them: no seeded manuscript holds a Title-Case token of these spans.

    [Fact]
    public async Task MultiParticleNameSpanTokens_AreNeverHarvested_SoTheEntityLeverCannotMaskTheClassifierRule()
    {
        // If any Title-Case token of these spans were written into the seeded Hebrew prose, the provider would
        // harvest it (one mid-sentence mention is enough) and the d6 report would credit the entity lever for
        // gating the multi-particle shapes, hiding that the classifier rule carries them alone.
        using var fixtureBooks = await PreservationFixtureBooks.CreateAsync();
        var entities = await fixtureBooks.HebrewBookEntitiesAsync();

        foreach (var token in PreservationFixtureBooks.MultiParticleNameSpanTokens)
        {
            Assert.False(entities.Contains(token),
                $"'{token}' belongs to a be-c01 P0 name span and was HARVESTED from the seeded manuscript. Those " +
                "shapes must be gated by the CLASSIFIER's name-span rule with no entity help — remove the token " +
                "from the seeded prose (PreservationFixtureBooks.SeedHebrewNativeBook), do not let the entity " +
                "lever mask the rule the d6 report exists to evidence.");
        }
    }

    // The SYNOPSIS book: the offline half of the live Synopsis preservation run. If the provider stops
    // harvesting the book's names, or starts harvesting the deliberately unseeded tokens, the live report's gate
    // attribution is wrong: it credits the entity lever for a classifier rule's work, or the reverse.

    [Fact]
    public async Task SynopsisBook_HarvestsEveryLatinNameTheSynopsisFixtureDependsOn()
    {
        using var fixtureBooks = await PreservationFixtureBooks.CreateAsync();
        var entities = await fixtureBooks.SynopsisBookEntitiesAsync();
        var set = Assert.IsType<BookEntitySet>(entities);

        foreach (var name in PreservationFixtureBooks.SynopsisBookLatinNames)
        {
            Assert.True(entities.Contains(name),
                $"The REAL BookEntityProvider did not harvest '{name}' from the SYNOPSIS book's manuscript. A " +
                "missing harvest makes the live q1 report's GATE ATTRIBUTION a lie: after c3's paragraph-head " +
                "rule (7b), only ONE synopsis name is entity-LOAD-BEARING (the VALUE-initial `Odessa`, which " +
                "neither rule (7) nor rule (7b) can spare on its own) and would reach the repair model instead " +
                "of being gated; every other name here is now carried by a classifier rule, so a missing " +
                "harvest for it would still mis-attribute which lever spared it, even though it would not flip " +
                "the gated outcome.");
            Assert.Contains(name, set.ManuscriptTokens);
        }
    }

    [Fact]
    public async Task SynopsisBook_DoesNotHarvestTheDeliberatelyUnseededTokens()
    {
        // Each of these tokens must be gated by a classifier rule alone: `Chekhov` by rule (7b),
        // `Winter`/`Letters` by rule (5), `NKVD` by rule (6) (ALL-CAPS, so never harvestable), `Vries` by rule (7).
        // If one starts harvesting, the live report credits the entity lever for the classifier's work.
        using var fixtureBooks = await PreservationFixtureBooks.CreateAsync();
        var entities = await fixtureBooks.SynopsisBookEntitiesAsync();

        foreach (var token in PreservationFixtureBooks.SynopsisBookNonHarvestedTokens)
        {
            Assert.False(entities.Contains(token),
                $"'{token}' was harvested from the SYNOPSIS book's manuscript, but the q1 fixture depends on it " +
                "NOT being an entity — see the block comment above PreservationFixtureBooks.SynopsisCases.");
        }
    }

    [Fact]
    public async Task SynopsisCases_HaveTheGateAttributionTheQ1ReportClaims()
    {
        // The attribution the live report prints: a case with a GatingEntity is spared by an entity the real
        // provider harvested; every other case is carried by a classifier rule, so classifier rule (7b)
        // (Title-Case at a line head) gates `Chekhov` and the live preservation figure is a property of the
        // deterministic gate. Case (6) `Odessa` is VALUE-initial, which (7b) does not claim, so the entity lever
        // gates it alone. History: docs/ANALYSIS_OUTPUT_REPAIR.md.
        using var fixtureBooks = await PreservationFixtureBooks.CreateAsync();

        var reachesModel = new List<string>();
        foreach (var c in PreservationFixtureBooks.SynopsisCases)
        {
            var entities = await fixtureBooks.EntitiesForAsync(c);
            var gate = PreservationFixtureBooks.AttributeGate(c, entities);

            if (c.GatingEntity is not null)
            {
                Assert.False(gate.RequiredEntityMissing,
                    $"FINDING: [{c.Cls}] '{c.Token}' requires the book-entity '{c.GatingEntity}', which the REAL " +
                    "BookEntityProvider did NOT produce.");
                Assert.True(gate.EntityLoadBearing,
                    $"[{c.Cls}] '{c.Token}' is no longer gated BY THE ENTITY SET — the q1 report would credit a " +
                    "classifier rule for the entity lever's work.");
            }

            if (gate.ReachesModel)
            {
                reachesModel.Add(c.Token);
            }
        }

        Assert.True(reachesModel.Count == 0,
            $"{reachesModel.Count} synopsis value(s) still reach the repair model ({string.Join(", ", reachesModel)}). " +
            "After c3's rule (7b) every synopsis case must be gated deterministically — if 'Chekhov' is back in " +
            "this list, rule (7b) has regressed and q2 scope (ii) would re-measure the SAME false positive q1 " +
            "already priced.");

        // NON-VACUITY: the list is empty because a RULE gates every case, not because the attribution helper
        // stopped detecting model-reaching cases. Strip the paragraph break out of the Chekhov value and the
        // very same run must go back to reaching the model: it is (7b), specifically, that carries it.
        var chekhov = PreservationFixtureBooks.SynopsisCases.Single(c => c.Token == "Chekhov");
        var flattened = chekhov.Value.Replace("\n\n", " ");
        var flattenedRuns = LatinInHebrewContentDetector.DetectForeignRuns(flattened, chekhov.Expected);
        Assert.NotEmpty(ForeignRunClassifier.RunsToRepair(flattenedRuns, flattened, chekhov.Expected, null));
    }

    [Fact]
    public void SynopsisLeakCases_EachCarryExactlyOneLatinRun_AndItIsTheLeak()
    {
        // The d5 instrument's seed contract: exactly one Latin run, the leak, or the row reports SEED-ERR and
        // measures nothing. Also pins the leak as REPAIR with no entity set, so a synopsis-length value has not
        // picked up a name-span or quote gate that spares it.
        foreach (var leak in PreservationFixtureBooks.SynopsisLeakCases)
        {
            var runs = LatinInHebrewContentDetector.DetectForeignRuns(leak.Value, ExpectedScript.Hebrew);
            Assert.True(runs.Count == 1,
                $"[{leak.Label}] produced {runs.Count} Latin run(s) " +
                $"({string.Join(", ", runs.Select(r => $"'{r.Text}'"))}); the d5 instrument requires exactly one.");
            Assert.Equal(leak.Leak, runs[0].Text);

            var repairRuns = ForeignRunClassifier.RunsToRepair(runs, leak.Value, ExpectedScript.Hebrew, null);
            Assert.True(repairRuns.Count == 1, $"[{leak.Label}] the leak is not classified REPAIR.");
        }
    }

    [Fact]
    public void SynopsisCases_AreActuallyMultiParagraph_AndProperNounDense()
    {
        // NON-VACUITY. The synopsis set exists for its shape: multi-paragraph editorial prose (SynopsisHe asks
        // for 3-5 paragraphs) dense in proper nouns. Pinning it keeps an edit from shrinking the fixture back
        // to the one-line, analysis-shaped values of the other cases.
        foreach (var c in PreservationFixtureBooks.SynopsisCases)
        {
            var paragraphs = c.Value.Split("\n\n", StringSplitOptions.RemoveEmptyEntries).Length;
            Assert.True(paragraphs >= 3, $"[{c.Cls}] has {paragraphs} paragraph(s); SynopsisHe asks for 3-5.");
            Assert.True(c.Value.Length >= 400, $"[{c.Cls}] is only {c.Value.Length} chars — not synopsis length.");
        }

        // At least one value must carry 4+ distinct Latin runs: the DENSITY is the risk being measured.
        Assert.Contains(PreservationFixtureBooks.SynopsisCases, c =>
            LatinInHebrewContentDetector.DetectForeignRuns(c.Value, ExpectedScript.Hebrew)
                .Select(r => r.Text).Distinct().Count() >= 4);
    }

    [Fact]
    public void MultiParticleNameSpans_ClassifyEveryRunLeave_WithNoEntitySetAtAll()
    {
        // The classifier rule alone carries the multi-particle shapes: with no entity set at all
        // (`bookEntities: null`) no run is REPAIR, so no model call. Red means the name-span walk regressed and
        // the repair model would splice Hebrew into book titles and surnames.
        var p0 = PreservationFixtureBooks.Cases
            .Where(c => PreservationFixtureBooks.MultiParticleClasses.Contains(c.Cls))
            .ToList();

        Assert.Equal(3, p0.Count); // The Lord of the Rings / Mies van der Rohe / Charles de la Rue

        foreach (var c in p0)
        {
            var runs = LatinInHebrewContentDetector.DetectForeignRuns(c.Value, c.Expected);

            // NON-VACUITY: the detector really does produce the multi-token name span (>= 4 word-level Latin
            // runs, two of them the adjacent lowercase particles). Without this the test could pass on a value
            // the detector never even looked at.
            Assert.True(runs.Count >= 4,
                $"[{c.Cls}] '{c.Token}': the detector produced only {runs.Count} run(s) — the P0 shape is not " +
                "being exercised at all.");
            Assert.True(
                runs.Count(r => r.Text.All(char.IsLower)) >= 2,
                $"[{c.Cls}] '{c.Token}': fewer than TWO all-lowercase runs — the ADJACENT-particle shape (the " +
                "thing be-c01 fixed) is not present in this value.");

            var repairRuns = ForeignRunClassifier.RunsToRepair(runs, c.Value, c.Expected, bookEntities: null);

            Assert.True(repairRuns.Count == 0,
                $"[{c.Cls}] '{c.Token}': {repairRuns.Count} run(s) ({string.Join(", ", repairRuns.Select(r => $"'{r.Text}'"))}) " +
                "are classified REPAIR with NO entity set. The be-c01 name-span walk must LEAVE every run of a " +
                "Title-Case Latin name span, including two ADJACENT lowercase particles — otherwise the d3 model " +
                "splices Hebrew into the name/title and validation-by-re-detect cannot see it.");
        }
    }
}
