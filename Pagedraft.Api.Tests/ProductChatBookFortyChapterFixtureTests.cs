using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using Pagedraft.Api.Models;
using Pagedraft.Api.Services.Analysis;
using Pagedraft.Api.Services.Chat;
using Xunit;
using Xunit.Abstractions;

namespace Pagedraft.Api.Tests;

/// <summary>
/// A 40-chapter Hebrew book driven through <see cref="ProductChatBudget.Compose"/> DETERMINISTICALLY (no
/// model, GPU, network or database), to measure the trim cascade on book-scoped traffic at real density.
/// Blocks, ranks, keys and excerpts come from the same pure static methods
/// <c>BookChatContextReader.ReadAsync</c> calls, in its block order; only the database I/O is replaced.
/// The fixture data and the <c>Assemble</c>/<c>ComposeFor</c> helpers are the other half of this
/// partial class, <c>ProductChatBookFortyChapterFixture.cs</c>.
///
/// <para><b>THE DENSITY TRAP.</b> Each chapter is round-tripped through a real
/// <c>ChunkSummary.StructuredJson</c> string and <c>StructuredChunkSummaryParser.Parse</c>, then mapped
/// into <c>ChapterBrief</c> as <c>BookSummaryService.ComposeChapterBriefsAsync</c> does (<c>Summary</c>
/// null, the structured fields carry the signal). Density in a field
/// <c>BookContextAssembler.FormatChapterBrief</c> never reads would render near-empty and green every
/// assertion below vacuously.</para>
/// </summary>
public partial class ProductChatBookFortyChapterFixtureTests
{
    private readonly ITestOutputHelper _output;

    public ProductChatBookFortyChapterFixtureTests(ITestOutputHelper output) => _output = output;

    /// <summary>
    /// THE NUMBER THIS WHOLE FIXTURE STANDS OR FALLS ON, measured through the REAL
    /// <c>BookContextAssembler.FormatChapterBrief</c> and <see cref="ProductChatBudget.EstimateTokens"/>.
    /// A real dev-DB sample formats to ~700-800 tokens per chapter; this asserts the fixture lands in the
    /// same order of magnitude, with a floor far enough above zero that a degenerate (near-empty) brief
    /// fails rather than passes silently.
    /// </summary>
    [Fact]
    public void TheFixture_HitsRealStructuredDensity_ThroughTheRealFormatChapterBrief()
    {
        var briefs = BuildBriefs();
        Assert.Equal(ChapterCount, briefs.Count);

        var perChapterTokens = briefs
            .Select(b => ProductChatBudget.EstimateTokens(BookContextAssembler.FormatChapterBrief(b)))
            .ToList();

        var avg = perChapterTokens.Average();
        var min = perChapterTokens.Min();
        var max = perChapterTokens.Max();

        _output.WriteLine(
            $"achieved density: avg {avg:F0} tokens/chapter (min {min}, max {max}) across {ChapterCount} " +
            "chapters, measured through the real FormatChapterBrief + EstimateTokens. d1's real-DB sample: " +
            "~700-800 tokens/chapter.");

        Assert.True(avg is >= 550 and <= 950,
            $"average formatted chapter-brief density was {avg:F0} tokens across {ChapterCount} chapters " +
            $"(min {min}, max {max}); d1's real-DB measurement was ~700-800 tokens/chapter through the " +
            "same FormatChapterBrief - outside this band the fixture is not representative of production " +
            "density in either direction.");

        // VACUITY GUARD: not one chapter is near-empty. A degenerate brief (the num_ctx-truncation shape
        // StructuredChunkSummaryParser.IsDegenerate names) would pull the average down without every
        // chapter failing individually, so the floor is checked per-chapter, not only on the average.
        Assert.True(min >= 300,
            $"the thinnest chapter brief in the fixture estimated only {min} tokens; every chapter must " +
            "carry real structured content or a downstream assertion could be passing against an " +
            "accidentally-empty chapter rather than a representative one.");
    }

    /// <summary>
    /// SHAPE 1: book-level backbone only. No chapter, character or dimension key - "what happens in my
    /// book" grounds in the statuses, the book brief, and (per <c>RankChapterBriefs</c>'s no-keys
    /// fallback) the first <see cref="BookChatContextReader.MaxChapterBriefs"/> chapters in book order.
    /// </summary>
    [Fact]
    public void Shape1_BackboneOnly_FitsComfortably_AndTheStatusBlockSurvives()
    {
        const string question = "מה קורה בספר שלי?";

        var briefs = BuildBriefs();
        var findings = BuildFindings();
        var register = BuildRegister();
        var assembled = Assemble(question, briefs, findings, register, new Dictionary<int, string>());

        Assert.True(assembled.Keys.IsEmpty, "shape 1 must resolve to no chapter/character/dimension key");
        Assert.Empty(assembled.EscalatedWhole);
        Assert.Empty(assembled.EscalatedExcerpt);

        var composed = ComposeFor(question, assembled.Blocks);

        Assert.Contains(BookArtifactRefs.StatusSummary, composed.BookBlocks.SelectMany(b => b.References));
        Assert.False(composed.StillOverBudget,
            $"shape 1 (backbone only) estimated {composed.EstimatedTokens}/{composed.BudgetTokens} tokens " +
            "and should never be the shape that overruns the budget.");
    }

    /// <summary>
    /// SHAPE 2: a multi-chapter question via a CHARACTER, not a chapter number. מרים כהן's name is
    /// planted in every chapter whose order is a multiple of 3 (14 of 40 chapters) with no location cue,
    /// so this grounds in up to <see cref="BookChatContextReader.MaxChapterBriefs"/> of THOSE briefs and
    /// triggers NO escalation.
    /// </summary>
    [Fact]
    public void Shape2_MultiChapterViaCharacter_PullsSeveralBriefs_WithNoEscalation()
    {
        const string question = "מה קורה עם מרים כהן במהלך הספר?";

        var briefs = BuildBriefs();
        var findings = BuildFindings();
        var register = BuildRegister();
        var assembled = Assemble(question, briefs, findings, register, new Dictionary<int, string>());

        Assert.Contains(Miriam, assembled.Keys.CharacterNames);
        Assert.False(assembled.Keys.HasLocationCue, "a bare character name must not carry a location cue");
        Assert.Empty(assembled.Keys.EscalationChapterOrders);
        Assert.Empty(assembled.EscalatedWhole);
        Assert.Empty(assembled.EscalatedExcerpt);

        var briefRefs = assembled.Blocks
            .Where(b => b.Kind == BookArtifactKind.ChapterBrief)
            .SelectMany(b => b.References)
            .Where(r => r.StartsWith(BookArtifactRefs.ChapterBriefPrefix, StringComparison.Ordinal))
            .ToList();

        // VACUITY GUARD: character-based ranking really did select MORE THAN ONE chapter - otherwise this
        // is indistinguishable from shape 1's fallback.
        Assert.True(briefRefs.Count > 1, $"expected several chapter briefs ranked by character match, got {briefRefs.Count}");
        Assert.True(briefRefs.Count <= BookChatContextReader.MaxChapterBriefs);

        var composed = ComposeFor(question, assembled.Blocks);
        Assert.Contains(BookArtifactRefs.StatusSummary, composed.BookBlocks.SelectMany(b => b.References));
    }

    /// <summary>
    /// SHAPE 3: a question escalating a WHOLE chapter. "chapter 40" resolves ONLY to order 39: the author
    /// counts from 1, so a bare number names the one chapter they counted to, and order 40 does not exist.
    /// Order 39's raw text is short enough to fit the whole 7,200-token escalation slice.
    /// </summary>
    [Fact]
    public void Shape3_EscalatesAWholeChapter_AndTheEscalatedTextSurvivesTrimming()
    {
        const string question = "מה קורה בפרק 40?";
        const int order = 39;

        var briefs = BuildBriefs();
        var findings = BuildFindings();
        var register = BuildRegister();
        var rawText = new Dictionary<int, string> { [order] = BuildShortChapterText() };

        Assert.True(ProductChatBudget.EstimateTokens(rawText[order]) < BookChatExcerpts.EscalationBudgetTokens,
            "shape 3's fixture chapter must fit the escalation slice WHOLE, or this is measuring shape 4");

        var assembled = Assemble(question, briefs, findings, register, rawText);

        Assert.Equal(new[] { order }, assembled.Keys.EscalationChapterOrders);
        Assert.Equal(new[] { order }, assembled.EscalatedWhole);
        Assert.Empty(assembled.EscalatedExcerpt);
        // The escalated chapter's OWN brief must not also be selected: the escalation excludes it.
        Assert.DoesNotContain(order, BookChatContextReader
            .RankChapterBriefs(briefs, assembled.Keys, assembled.EscalatedWhole)
            .Select(r => r.Brief.Order));

        var composed = ComposeFor(question, assembled.Blocks);

        Assert.Contains(BookArtifactRefs.ChapterText(order), composed.BookBlocks.SelectMany(b => b.References));
        Assert.Contains(BookArtifactRefs.StatusSummary, composed.BookBlocks.SelectMany(b => b.References));
        Assert.DoesNotContain(BookArtifactRefs.ChapterText(order), composed.DroppedBookRefs);
    }

    /// <summary>
    /// SHAPE 4: a question escalating an OVER-BUDGET chapter. "chapter 0" resolves ONLY to order 0 (order
    /// -1 does not exist), and chapter 0's raw text (~14,000 tokens, the size of the longest real chapter
    /// measured, ~14,006) alone exceeds the whole 7,200-token escalation slice, so it must degrade to a
    /// labeled excerpt rather than ride along whole.
    /// </summary>
    [Fact]
    public void Shape4_EscalatesAnOverBudgetChapter_AndDegradesToAnExcerpt()
    {
        const string question = "מה קורה בפרק 0 עם הספינה הטבועה?";
        const int order = 0;

        var briefs = BuildBriefs();
        var findings = BuildFindings();
        var register = BuildRegister();
        var rawText = new Dictionary<int, string> { [order] = BuildLongChapterText() };

        Assert.True(ProductChatBudget.EstimateTokens(rawText[order]) > BookChatExcerpts.EscalationBudgetTokens,
            "shape 4's fixture chapter must NOT fit the escalation slice whole, or this is measuring shape 3");

        var assembled = Assemble(question, briefs, findings, register, rawText);

        Assert.Equal(new[] { order }, assembled.Keys.EscalationChapterOrders);
        Assert.Empty(assembled.EscalatedWhole);
        Assert.Equal(new[] { order }, assembled.EscalatedExcerpt);

        var textBlock = assembled.Blocks.Single(b => b.Kind == BookArtifactKind.ChapterText);
        Assert.Contains("EXCERPT, not the whole chapter", textBlock.Text, StringComparison.Ordinal);
        // The lexical match found the planted sentence rather than merely falling back to the opening.
        Assert.Contains("הספינה הטבועה", textBlock.Text, StringComparison.Ordinal);

        var composed = ComposeFor(question, assembled.Blocks);

        Assert.Contains(BookArtifactRefs.ChapterText(order), composed.BookBlocks.SelectMany(b => b.References));
        Assert.Contains(BookArtifactRefs.StatusSummary, composed.BookBlocks.SelectMany(b => b.References));
        Assert.DoesNotContain(BookArtifactRefs.ChapterText(order), composed.DroppedBookRefs);
    }

    /// <summary>
    /// SHAPE 5: a dimension question pulling many findings. Ten seeded "pacing" findings exceed
    /// <see cref="BookChatContextReader.MaxFindings"/> (8), so the selection CAP has something real to
    /// trim, and chapters whose themes carry the Hebrew pacing marker (every 5th) outrank the rest for the
    /// chapter-brief slots too. This test asserts only the findings half; the brief ranking in both
    /// languages is pinned by
    /// <c>ProductChatBookServiceTests.ADimensionQuestion_RanksBriefsWhoseMarkersNameItInEitherLanguage</c>.
    /// </summary>
    [Fact]
    public void Shape5_DimensionQuestion_CapsAtMaxFindings_RankedByTheDimension()
    {
        const string question = "מה אתם אומרים על הקצב בספר שלי?";

        var briefs = BuildBriefs();
        var findings = BuildFindings();
        var register = BuildRegister();

        // VACUITY GUARD: there really are more pacing findings than the cap allows.
        var pacingFindingCount = findings.Count(f => f.Dimension == "pacing");
        Assert.True(pacingFindingCount > BookChatContextReader.MaxFindings,
            $"fixture seeded only {pacingFindingCount} pacing findings; the cap ({BookChatContextReader.MaxFindings}) " +
            "has nothing real to trim without more than that.");

        var assembled = Assemble(question, briefs, findings, register, new Dictionary<int, string>());

        Assert.Contains("pacing", assembled.Keys.Dimensions);

        var findingRefs = assembled.Blocks
            .Where(b => b.Kind == BookArtifactKind.Finding)
            .ToList();
        Assert.Equal(BookChatContextReader.MaxFindings, findingRefs.Count);

        var pacingCited = findingRefs.Count(b => b.Text.Contains("Dimension: pacing", StringComparison.Ordinal));
        Assert.True(pacingCited == BookChatContextReader.MaxFindings,
            $"expected every one of the {BookChatContextReader.MaxFindings} selected findings to be a " +
            $"pacing finding (the strongest-ranked dimension), got {pacingCited}");

        var composed = ComposeFor(question, assembled.Blocks);
        Assert.Contains(BookArtifactRefs.StatusSummary, composed.BookBlocks.SelectMany(b => b.References));
    }

    /// <summary>
    /// All five shapes plus one combined-pressure case, reported through <see cref="ITestOutputHelper"/>
    /// (<c>dotnet test -v normal</c> prints it) so the numbers are inspectable from every run, not just a
    /// failing one. The sixth row adds the full 8-turn Hebrew history to the heaviest single shape
    /// (the over-budget escalation), the one combination no single shape tests.
    /// </summary>
    [Fact]
    public void AcrossAllFiveShapes_TheStatusBlockSurvives_AndReportsTheRealNumbers()
    {
        var briefs = BuildBriefs();
        var findings = BuildFindings();
        var register = BuildRegister();

        var shapes = new (string Name, string Question, IReadOnlyDictionary<int, string> RawText, bool WithFullHistory)[]
        {
            ("1 backbone-only", "מה קורה בספר שלי?", new Dictionary<int, string>(), false),
            ("2 multi-chapter (character)", "מה קורה עם מרים כהן במהלך הספר?", new Dictionary<int, string>(), false),
            ("3 escalate-whole", "מה קורה בפרק 40?", new Dictionary<int, string> { [39] = BuildShortChapterText() }, false),
            ("4 escalate-over-budget", "מה קורה בפרק 0 עם הספינה הטבועה?", new Dictionary<int, string> { [0] = BuildLongChapterText() }, false),
            ("5 dimension (pacing)", "מה אתם אומרים על הקצב בספר שלי?", new Dictionary<int, string>(), false),
            ("6 shape4 + full 8-turn Hebrew history (combined pressure)",
                "מה קורה בפרק 0 עם הספינה הטבועה?", new Dictionary<int, string> { [0] = BuildLongChapterText() }, true),
        };

        var report = new StringBuilder();
        report.AppendLine(
            "shape | estimated tokens | budget | pct | still-over-budget | dropped book refs | dropped guides | " +
            "dropped history turns | status survived");

        foreach (var (name, question, rawText, withHistory) in shapes)
        {
            var assembled = Assemble(question, briefs, findings, register, rawText);
            var history = withHistory ? FullHebrewHistory() : null;
            var composed = ComposeFor(question, assembled.Blocks, history);

            var statusSurvived = composed.BookBlocks.SelectMany(b => b.References).Contains(BookArtifactRefs.StatusSummary);
            var droppedKinds = string.Join(", ", composed.DroppedBookRefs.Select(DescribeRefKind).Distinct());
            var pct = 100.0 * composed.EstimatedTokens / composed.BudgetTokens;

            report.AppendLine(
                $"{name} | {composed.EstimatedTokens} | {composed.BudgetTokens} | {pct:F1}% | " +
                $"{composed.StillOverBudget} | [{droppedKinds}] | {composed.DroppedGuideIds.Count} | " +
                $"{composed.DroppedTurns} | {statusSurvived}");

            if (withHistory)
            {
                // History absorbs the combined pressure: every turn drops. The turn count is checked too,
                // so this row cannot match shape 4 for the wrong reason (FullHebrewHistory() yielding none).
                Assert.Equal(ProductChatService.MaxHistoryTurns, history!.Count);
                Assert.Equal(ProductChatService.MaxHistoryTurns, composed.DroppedTurns);
            }

            // THE INVARIANT THIS TEST PINS, for real, across every shape including the combined one:
            // the tutoring floor never goes missing while a bookId is in scope.
            Assert.True(statusSurvived, $"shape '{name}' lost the never-droppable status block");
        }

        _output.WriteLine(report.ToString());

        // VACUITY GUARD: the report is not vacuous praise - at least one shape genuinely used more than
        // half the budget, so "nothing was dropped" reflects real headroom, not an empty fixture.
        Assert.Contains(shapes, s =>
        {
            var assembled = Assemble(s.Question, briefs, findings, register, s.RawText);
            var composed = ComposeFor(s.Question, assembled.Blocks, s.WithFullHistory ? FullHebrewHistory() : null);
            return composed.EstimatedTokens > composed.BudgetTokens / 2;
        });
    }

    /// <summary>
    /// THE PRICE OF CARRYING THE AUTHOR'S OWN SUMMARY for an escalated chapter, whose structured brief is
    /// withheld: the summary rides as a block of its own. This is its WORST case, shape 4's over-budget
    /// escalation (the whole 7,200-token slice) plus the full 8-turn Hebrew history. The delta is
    /// reported through <see cref="ITestOutputHelper"/>; the assertions pin what holds regardless of the
    /// number: the summary is in the prompt, the status block survives, and the cost lands only in the
    /// lowest drop tiers.
    /// </summary>
    [Fact]
    public void TheAuthorSummaryOfAnEscalatedChapter_CostsLittle_AndDropsNothing()
    {
        const string question = "מה קורה בפרק 0 עם הספינה הטבועה?";
        const int order = 0;

        // A REAL author summary length, not a token: the flat surface is prose the author wrote, so a
        // one-line stub would under-report the cost it is here to measure.
        var authorSummary = string.Join(" ", Enumerable.Repeat(
            "בסיכום שלי כתבתי שמרים מגלה את היומן בתא ההגה ומבינה שכתב היד אינו של אביה, " +
            "ושכל מה שסופר לה על הלילה ההוא היה גרסה אחת בלבד מתוך כמה.", 3));

        var briefs = BuildBriefs();
        var findings = BuildFindings();
        var register = BuildRegister();
        var rawText = new Dictionary<int, string> { [order] = BuildLongChapterText() };
        var history = FullHebrewHistory();

        var without = ComposeFor(question, Assemble(question, briefs, findings, register, rawText).Blocks, history);

        var withAssembled = Assemble(
            question, briefs, findings, register, rawText,
            authorSummariesByOrder: new Dictionary<int, string> { [order] = authorSummary });
        var with = ComposeFor(question, withAssembled.Blocks, history);

        // VACUITY GUARD: the summary really is being carried, and as its OWN block with its own ref -
        // otherwise the "delta" below would be the cost of nothing.
        Assert.Contains(BookArtifactRefs.ChapterSummary(order), with.BookBlocks.SelectMany(b => b.References));
        Assert.DoesNotContain(BookArtifactRefs.ChapterSummary(order), without.BookBlocks.SelectMany(b => b.References));

        // An escalated chapter's structured brief is not carried, with the summary or without it.
        Assert.DoesNotContain(BookArtifactRefs.ChapterBrief(order), with.BookBlocks.SelectMany(b => b.References));

        var delta = with.EstimatedTokens - without.EstimatedTokens;
        _output.WriteLine(
            $"F-7 author-summary cost on the 40-chapter book, worst case (over-budget escalation + full " +
            $"8-turn Hebrew history): {without.EstimatedTokens} -> {with.EstimatedTokens} of " +
            $"{with.BudgetTokens} tokens (+{delta}, " +
            $"{100.0 * without.EstimatedTokens / without.BudgetTokens:F1}% -> " +
            $"{100.0 * with.EstimatedTokens / with.BudgetTokens:F1}%); dropped book refs " +
            $"[{string.Join(", ", with.DroppedBookRefs.Select(DescribeRefKind).Distinct())}]; " +
            $"still over budget: {with.StillOverBudget}");

        // Asserted on the author's own WORDS in the instruction, not on the token delta: this case
        // composes AT the budget, so the trimmer answers every added block by dropping a cheaper one and
        // the delta's sign depends on which blocks swapped.
        Assert.Contains(authorSummary[..80], with.Instruction, StringComparison.Ordinal);
        Assert.DoesNotContain(authorSummary[..80], without.Instruction, StringComparison.Ordinal);

        // At a full budget no added block is free, so the cost must land in the designed drop order
        // (BookArtifactKind's numeric order): findings, then the analysis history, then structured briefs
        // of chapters the question did not name. What must NOT drop is asserted positively below.
        Assert.False(with.StillOverBudget);

        var carried = with.BookBlocks.SelectMany(b => b.References).ToList();
        Assert.Contains(BookArtifactRefs.StatusSummary, carried);
        Assert.Contains(BookArtifactRefs.ChapterText(order), carried);
        Assert.Contains(BookArtifactRefs.ChapterSummary(order), carried);
        Assert.Contains(BookArtifactRefs.BookBrief, carried);

        // The register is BookArtifactKind 4, the first tier the trimmer must not reach: asserted so the
        // allowed drops below are a line and not an open door.
        Assert.Contains(BookArtifactRefs.Register, carried);

        // VACUITY GUARD: something WAS given up here, so the claim below is a statement about a non-empty
        // set and not a loop that never ran.
        Assert.NotEmpty(with.DroppedBookRefs);
        Assert.All(with.DroppedBookRefs, reference =>
            Assert.True(
                reference.StartsWith(BookArtifactRefs.FindingPrefix, StringComparison.Ordinal)
                || string.Equals(reference, BookArtifactRefs.History, StringComparison.Ordinal)
                || reference.StartsWith(BookArtifactRefs.ChapterBriefPrefix + ":", StringComparison.Ordinal),
                $"'{reference}' was given up. Only the three lowest tiers of BookArtifactKind may be - " +
                "findings first, then the analysis history, then a structured chapter brief - because " +
                "everything above them either is the manuscript itself (the escalated text, the author's " +
                "own summary) or is what turns a name into a person (the register)."));
    }

    /// <summary>
    /// PIN THE CEILING, DO NOT RE-MEASURE IT. At 8,000, <see cref="BookChatExcerpts.EscalationBudgetTokens"/>
    /// turns <see cref="TheAuthorSummaryOfAnEscalatedChapter_CostsLittle_AndDropsNothing"/> red (the
    /// trimmer drops the register, BookArtifactKind 4), and that test only runs the constant as it
    /// stands, so a smaller raise could drift past the bound unseen. This guard does not recompose the
    /// fixture; it makes a raise a deliberate edit of this pin plus a re-run of that test.
    /// </summary>
    [Fact]
    public void EscalationBudgetTokens_DoesNotDriftAboveTheMeasuredCeiling()
    {
        Assert.True(
            BookChatExcerpts.EscalationBudgetTokens <= 7_200,
            $"EscalationBudgetTokens is {BookChatExcerpts.EscalationBudgetTokens}, above the measured " +
            "ceiling of 7,200. This constant was measured, not chosen: raising it to 8,000 was tried " +
            $"during review and went RED on " +
            $"{nameof(TheAuthorSummaryOfAnEscalatedChapter_CostsLittle_AndDropsNothing)} above, because on " +
            "the deliberately saturated 40-chapter case the trimmer reached past the findings and the " +
            "history tiers and dropped the REGISTER (BookArtifactKind 4) - the first tier that test's " +
            "positive assertions say must not drop. Raising this constant is not a one-character edit: " +
            $"re-run {nameof(TheAuthorSummaryOfAnEscalatedChapter_CostsLittle_AndDropsNothing)} at the new " +
            "value and re-read its assertions (Assert.Contains(BookArtifactRefs.Register, carried) and the " +
            "DroppedBookRefs allow-list) before moving this pin. Do not just edit this number.");
    }

    /// <summary>
    /// <c>"order":1</c> is a substring of <c>"order":10</c> to <c>"order":19</c>, so a substring probe of
    /// the anchors JSON in <see cref="BookChatContextReader.FindingRank"/> would score findings anchored at
    /// orders 10-19 as matches for order 1; only a book with ten or more chapters can show it. A THEORY
    /// over two decades because the defect is a class, not an instance. Each case asserts the collider
    /// ranks exactly as an unanchored control, the GENUINE anchor still outranks it (a fix that broke real
    /// matching would be worse than the bug), and the control is the floor.
    /// </summary>
    [Theory]
    [InlineData(1)]  // the fixture anchors findings at 10, 14 and 17
    [InlineData(2)]  // and at 21, 24 and 28
    public void AChapterQuestion_DoesNotMatchFindingsAnchoredInAChapterThatOnlySharesItsLeadingDigits(
        int namedOrder)
    {
        var findings = BuildFindings();

        // Only the chapter key is set, so every rank below is the CHAPTER-ANCHOR term alone and no
        // dimension match can stand in for it.
        var keys = new BookArtifactSelector.BookQuestionKeys(
            ChapterOrders: new[] { namedOrder }, CharacterNames: Array.Empty<string>(),
            Dimensions: Array.Empty<string>(), HasLocationCue: false,
            EscalationChapterOrders: Array.Empty<int>());

        var unanchored = new BookFinding { Dimension = "theme", ChapterAnchorsJson = "[]" };
        var floor = BookChatContextReader.FindingRank(unanchored, keys);
        Assert.Equal(0.0, floor); // VACUITY GUARD: the control is genuinely the bottom of the scale.

        // VACUITY GUARD: this fixture really does anchor findings in the decade that merely shares this
        // chapter's leading digits, so the assertion loop below is not an empty one.
        var colliders = findings
            .Where(f => AnchorOrdersOf(f).Any(o => o != namedOrder && SharesLeadingDigits(o, namedOrder)))
            .ToList();
        Assert.NotEmpty(colliders);

        foreach (var collider in colliders)
        {
            var rank = BookChatContextReader.FindingRank(collider, keys);
            Assert.True(rank == floor,
                $"FindingRank scored {rank} (an unanchored finding scores {floor}) for a question naming " +
                $"chapter {namedOrder} on a finding anchored at " +
                $"{string.Join(", ", AnchorOrdersOf(collider))} - that chapter only SHARES the leading " +
                $"digits of {namedOrder}, it is not chapter {namedOrder}; anchors were " +
                $"{collider.ChapterAnchorsJson}");
        }

        // The same claim in the PRODUCTION anchor shape (BookReviewService.ProjectToEntity serializes a
        // List<FindingChapterAnchor>, so chapterId and title ride along): the digit boundary must hold
        // whatever the surrounding JSON looks like.
        var anchoredAtTwelve = new BookFinding
        {
            Dimension = "plot",
            ChapterAnchorsJson = ProductionAnchorsJson(namedOrder * 10 + 2),
        };
        var twelveRank = BookChatContextReader.FindingRank(anchoredAtTwelve, keys);
        Assert.True(twelveRank == floor,
            $"FindingRank scored {twelveRank} (floor {floor}) for a question naming chapter {namedOrder} " +
            $"on a finding anchored at chapter {namedOrder * 10 + 2}: {anchoredAtTwelve.ChapterAnchorsJson}");

        // AND THE GENUINE MATCH STILL WORKS: the findings actually anchored at the named chapter outrank
        // the control, so the boundary did not simply stop matching.
        var genuine = findings.Where(f => AnchorOrdersOf(f).Contains(namedOrder)).ToList();
        Assert.NotEmpty(genuine);

        foreach (var finding in genuine)
        {
            Assert.True(BookChatContextReader.FindingRank(finding, keys) > floor,
                $"a finding anchored at order {namedOrder} must outrank an unanchored one for a question " +
                $"naming chapter {namedOrder}; anchors were {finding.ChapterAnchorsJson}");
        }
    }

    /// <summary>True when <paramref name="order"/>'s decimal form begins with <paramref name="named"/>'s:
    /// the relation a substring probe of the anchors JSON cannot tell apart from equality.</summary>
    private static bool SharesLeadingDigits(int order, int named) =>
        $"{order}".StartsWith($"{named}", StringComparison.Ordinal);

    private static IReadOnlyList<int> AnchorOrdersOf(BookFinding finding) =>
        JsonSerializer.Deserialize<List<FindingChapterAnchor>>(finding.ChapterAnchorsJson)
            ?.Select(a => a.Order).ToList()
        ?? new List<int>();

    private static string ProductionAnchorsJson(params int[] orders) =>
        JsonSerializer.Serialize(orders
            .Select(o => new FindingChapterAnchor { ChapterId = Guid.NewGuid(), Order = o, Title = TitleFor(o) })
            .ToList());
}
