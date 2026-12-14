using System;
using System.Collections.Generic;
using System.Linq;
using Pagedraft.Api.Models;
using Pagedraft.Api.Services.Analysis;
using Pagedraft.Api.Services.Chat;
using Xunit;

namespace Pagedraft.Api.Tests;

/// <summary>
/// What the book artifacts license, and what of that survives to the prompt: places where an artifact
/// carries more than an answer would use, or an answer could assert more than the artifact carries. A
/// status count is not a list; a stale review's reason is this book's; the whole-vs-EXCERPT label
/// reaches the model and not the author; a finding is named by its dimension, not its routable guid;
/// and a chapter reference resolves to one chapter unless the book itself is ambiguous. Chapter orders
/// are 0-based on the wire and 1-based for the author.
///
/// <para>What a model does with a rule is a gate measurement. Pinned here, in both languages: the
/// artifact says the thing, the rule scopes it, and the retrieval's real uncertainty survives to the
/// prompt. Pure: no model, no GPU, no network, no database.</para>
/// </summary>
public class ProductChatBookScopingTests
{
    /// <summary>
    /// The premise the scoping rule rests on: the status block states a count and never WHICH chapters.
    /// If it grew a list, the scoping sentence below would be wrong.
    /// </summary>
    [Fact]
    public void TheStatusBlock_StatesACount_AndNamesNoChapter()
    {
        var block = BookArtifactBlocks.Statuses(
            Summary(total: 6, built: 3, stale: 3), Review(stale: true), Baseline(stale: 6));

        Assert.Contains("missing or out of date: 3", block.Text, StringComparison.Ordinal);

        // No per-chapter identity of any kind: the block speaks in totals and states.
        Assert.DoesNotContain("chapter 3", block.Text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("chapters 3", block.Text, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The rule scopes the count rather than prohibiting a list: it says what a count IS, which leaves
    /// the count sayable instead of leaving the model to work out what remains.
    /// </summary>
    [Theory]
    [InlineData("en", "counts and states, not lists", "which chapters they are is something it does not say")]
    [InlineData("he", "מספרים ומצבים ולא רשימות", "אילו פרקים אלה הוא אינו אומר")]
    public void TheRule_ScopesACountAsACount(string language, string countsNotLists, string notWhich)
    {
        var message = ProductChatPrompt.SystemMessage(language, bookAware: true);

        Assert.Contains(countsNotLists, message, StringComparison.Ordinal);
        Assert.Contains(notWhich, message, StringComparison.Ordinal);
    }

    /// <summary>
    /// A scalar the block states literally must not be restated as a different number: the rule asks for
    /// the numbers as written. Pinned in both languages because the block is rendered in English, so a
    /// Hebrew answer transcribes across scripts.
    /// </summary>
    [Theory]
    [InlineData("en", "Give its numbers exactly as written")]
    [InlineData("he", "מסור את המספרים שלו בדיוק כפי שהם כתובים")]
    public void TheRule_AsksForTheStatusNumbersAsWritten(string language, string asWritten)
        => Assert.Contains(asWritten, ProductChatPrompt.SystemMessage(language, bookAware: true),
                           StringComparison.Ordinal);

    /// <summary>
    /// Invented preconditions (telling an author to save chapter text that is already saved, inventing a
    /// cause for staleness) are scoped by tying the next step to the state that calls for it, rather than
    /// by forbidding the inventions one at a time.
    /// </summary>
    [Theory]
    [InlineData("en", "that state plus the next step it calls for")]
    [InlineData("he", "המצב הזה יחד עם הצעד הבא שהוא מחייב")]
    public void TheRule_TiesTheNextStepToTheState(string language, string tied)
        => Assert.Contains(tied, ProductChatPrompt.SystemMessage(language, bookAware: true),
                           StringComparison.Ordinal);

    /// <summary>
    /// "Why is my review out of date" has ONE answer for a given book, written in the status block as a
    /// named field the rule below can point at.
    /// </summary>
    [Fact]
    public void AStaleReview_NamesItsReason_AsANamedField()
    {
        var block = BookArtifactBlocks.Statuses(Summary(), Review(stale: true), Baseline());

        Assert.Contains(
            "state: BEHIND; reason: the briefs were rebuilt after this review",
            block.Text, StringComparison.Ordinal);

        // VACUITY GUARD: a review that is NOT stale states no reason, so the field above is the state and
        // not a label the renderer emits unconditionally.
        var ready = BookArtifactBlocks.Statuses(Summary(), Review(stale: false), Baseline());
        Assert.DoesNotContain("reason:", ready.Text, StringComparison.Ordinal);
        Assert.Contains("state: up to date", ready.Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("en", "where it names a reason, that reason is this book's reason")]
    [InlineData("he", "וכאשר הוא נוקב בסיבה, הסיבה הזו היא הסיבה של הספר הזה")]
    public void TheRule_PointsAWhyQuestionAtTheStatusReason(string language, string clause)
        => Assert.Contains(clause, ProductChatPrompt.SystemMessage(language, bookAware: true),
                           StringComparison.Ordinal);

    /// <summary>
    /// The whole-vs-excerpt label must not move: it is a safety property, deciding which grounding shape
    /// applies. Asserted EXACTLY as the model sees it, so softening the label to stop it leaking into
    /// answers fails a test instead of a gate.
    /// </summary>
    [Fact]
    public void BothChapterTextLabels_StillReachTheModelVerbatim()
    {
        // Composed in Hebrew on purpose: the label is language-INDEPENDENT and the author-facing name
        // line under it is not, so a localization that swept the label along with the line fails here.
        var whole = BookArtifactBlocks.ChapterText(
            "he", 7, "The Lighthouse", new BookChatExcerpts.Excerpt("Full text.", true, 3), 1);
        var partial = BookArtifactBlocks.ChapterText(
            "he", 7, "The Lighthouse", new BookChatExcerpts.Excerpt("A slice.", false, 3), 1);

        Assert.NotNull(whole);
        Assert.NotNull(partial);
        Assert.Contains("[CHAPTER 7, whole chapter]", whole!.Text, StringComparison.Ordinal);
        Assert.Contains("[CHAPTER 7 EXCERPT, not the whole chapter]", partial!.Text, StringComparison.Ordinal);
    }

    /// <summary>
    /// The prompt says who the labels are FOR. Quoting a label ("בפרק 'המגדלור' (חלקו הנתון כ'EXCERPT')")
    /// is the model explaining its own scaffolding to the author, so the rule states the reader's side
    /// and hands the distinction back to the sentence, which the mandated phrasing beside it supplies.
    /// </summary>
    [Theory]
    [InlineData("en", "the author never sees them", "only your own sentence carries that difference")]
    [InlineData("he", "והמחבר אינו רואה אותן", "רק המשפט שלך מעביר אליו את ההבחנה הזו")]
    public void TheRule_SaysTheLabelsAreNotForTheAuthor(string language, string neverSees, string yourSentence)
    {
        var message = ProductChatPrompt.SystemMessage(language, bookAware: true);

        Assert.Contains(neverSees, message, StringComparison.Ordinal);
        Assert.Contains(yourSentence, message, StringComparison.Ordinal);

        // And the mandated partial-coverage phrasing is beside it, or "say it in your sentence" points
        // at nothing.
        Assert.Contains(
            language == "en" ? "the parts you could read do and do not mention" : "מה החלקים שהצלחת",
            message, StringComparison.Ordinal);
    }

    /// <summary>
    /// The finding ref is a raw guid because the client's findings ledger routes on it. The header
    /// carries the dimension beside it, so the model can name a finding by copying rather than by
    /// printing the guid.
    /// </summary>
    [Fact]
    public void AFindingBlock_NamesItsDimensionInTheHeader_BesideTheRoutableGuid()
    {
        var id = Guid.Parse("11111111-2222-3333-4444-555555555555");
        var block = BookArtifactBlocks.Finding(
            new BookFinding
            {
                Id = id, Dimension = "pacing", Verdict = "needs-work", Severity = 2,
                Status = "open", Rationale = "The middle third slows."
            },
            rank: 1);

        Assert.Contains($"ref=finding:{id:D} the pacing finding", block.Text, StringComparison.Ordinal);
        Assert.Equal($"finding:{id:D}", block.References.Single());
    }

    /// <summary>
    /// The prompt says who is being written to. Without it the artifacts' cast is the only roster of
    /// names in scope, and the model can address the AUTHOR by a character's name. One scoping sentence,
    /// in the clause that already establishes what the artifacts are.
    /// </summary>
    [Theory]
    [InlineData("en", "You are writing to the AUTHOR of this book; the names in these artifacts are the people in it.")]
    [InlineData("he", "אתה כותב אל המחבר של הספר הזה; השמות שבפריטים האלה הם הדמויות שבו.")]
    public void TheRule_SaysWhoIsBeingWrittenTo(string language, string sentence)
    {
        Assert.Contains(sentence, ProductChatPrompt.SystemMessage(language, bookAware: true),
                        StringComparison.Ordinal);

        // And it is book-aware only, so the book-less message is untouched.
        Assert.DoesNotContain(sentence, ProductChatPrompt.SystemMessage(language, bookAware: false),
                              StringComparison.Ordinal);
    }

    /// <summary>
    /// A bare chapter number resolves to exactly one chapter. Orders are 0-based on the wire and every
    /// surface shows the author a 1-based number, so by counting the Nth chapter is order N-1.
    /// Grounding both readings would split the one raw-text slice between two chapters and hedge about
    /// a chapter the author did not ask about.
    /// </summary>
    [Fact]
    public void ABareChapterNumber_ResolvesToOneChapter_ByTheNumberTheAuthorCounts()
    {
        var keys = BookArtifactSelector.Select("מה קורה בפרק 5?", Chapters(8), register: null);

        Assert.Equal(new[] { 4 }, keys.ChapterOrders);
        Assert.Empty(keys.AmbiguousChapterNumbers);

        // And the raw-text slice goes to that one chapter.
        Assert.Equal(new[] { 4 }, keys.EscalationChapterOrders);
    }

    /// <summary>
    /// The title the author reads outranks the counting, so resolution is right on a book whose
    /// numbering does not line up with its positions. Here a prologue comes first, so position and title
    /// disagree everywhere, and the chapter the author calls "פרק 5" is the one titled that, never the
    /// fifth row.
    /// </summary>
    [Fact]
    public void ANumberedTitle_DecidesTheChapter_EvenWhenItsPositionDisagrees()
    {
        var withPrologue = new List<BookArtifactSelector.ChapterRef>
        {
            new(0, "פרולוג")
        };
        for (var i = 1; i <= 8; i++) withPrologue.Add(new BookArtifactSelector.ChapterRef(i, $"פרק {i}"));

        var keys = BookArtifactSelector.Select("מה קורה בפרק 5?", withPrologue, register: null);

        // Order 5 is the chapter TITLED "פרק 5"; the counting fallback would have said order 4.
        Assert.Equal(new[] { 5 }, keys.ChapterOrders);
        Assert.Empty(keys.AmbiguousChapterNumbers);
        Assert.Empty(keys.UnresolvedChapterNumbers);
        Assert.False(keys.NeedsChapterClarification);
    }

    /// <summary>
    /// A single-chapter import whose title carries "פרק 24" (a chapter exported and re-imported on its own)
    /// resolves by its title: by position neither order 23 nor order 24 exists, and the clarifying question
    /// is never asked of a book with one chapter.
    /// </summary>
    [Fact]
    public void ASingleChapterImport_ResolvesByItsOwnTitle()
    {
        var oneChapter = new[] { new BookArtifactSelector.ChapterRef(0, "איחוד היסודות פרק 24") };

        var keys = BookArtifactSelector.Select("על מה פרק 24?", oneChapter, register: null);

        Assert.Equal(new[] { 0 }, keys.ChapterOrders);
        Assert.Empty(keys.UnresolvedChapterNumbers);
        Assert.False(keys.NeedsChapterClarification);
    }

    /// <summary>
    /// What remains ambiguous is ambiguous in the book itself: two chapters really titled "פרק 2", as a
    /// manuscript that restarts its numbering in each part produces. Both ride and the selector records
    /// the ambiguity, because here asking is honest rather than a substitute for resolving.
    /// </summary>
    [Fact]
    public void TwoChaptersNamedTheSameNumber_AreRecordedAsAmbiguous()
    {
        var restarted = new[]
        {
            new BookArtifactSelector.ChapterRef(0, "פרק 1"),
            new BookArtifactSelector.ChapterRef(1, "פרק 2"),
            new BookArtifactSelector.ChapterRef(2, "פרק 1"),
            new BookArtifactSelector.ChapterRef(3, "פרק 2")
        };

        var keys = BookArtifactSelector.Select("מה קורה בפרק 2?", restarted, register: null);

        Assert.Equal(new[] { 1, 3 }, keys.ChapterOrders);
        var ambiguity = Assert.Single(keys.AmbiguousChapterNumbers);
        Assert.Equal("chapter 2", ambiguity.Reference);
        Assert.Equal(new[] { 1, 3 }, ambiguity.CandidateOrders);
    }

    /// <summary>
    /// A title many chapters share identifies none of them, and must not spend the raw-text budget on
    /// whichever two sort first: that gives a confident answer about two chapters chosen by sort order.
    /// The briefs still ride (the best available answer about רוני), and the note frames the answer: how
    /// many chapters bear the name, how many the briefs cover, and an offer to narrow to one.
    /// </summary>
    [Fact]
    public void ATitleManyChaptersShare_GroundsButDoesNotSpendRawText()
    {
        var povNamed = new[]
        {
            new BookArtifactSelector.ChapterRef(0, "אילון"),
            new BookArtifactSelector.ChapterRef(1, "רוני"),
            new BookArtifactSelector.ChapterRef(2, "אילון"),
            new BookArtifactSelector.ChapterRef(3, "רוני")
        };

        var keys = BookArtifactSelector.Select("מה קורה בפרק של רוני?", povNamed, register: null);

        Assert.Equal(new[] { 1, 3 }, keys.ChapterOrders);   // still grounds and ranks
        Assert.Empty(keys.EscalationChapterOrders);         // but spends nothing

        var ambiguity = Assert.Single(keys.AmbiguousChapterNumbers);
        Assert.Equal("\"רוני\"", ambiguity.Reference);
        Assert.Equal(new[] { 1, 3 }, ambiguity.CandidateOrders);
    }

    /// <summary>
    /// The ambient key cannot resolve an ambiguity: the ambient branch needs <c>orders.Count == 0</c>, and
    /// an ambiguity's candidates are in <c>orders</c>. A clarify chip re-asking with the chosen chapter as
    /// the AMBIENT key would be a no-op; a real one needs a REQUEST-side "the author chose this one" key
    /// above the textual reference, which changes the first assertion. Typing a POSITION the note names
    /// resolves one chapter and clears the ambiguity.
    /// </summary>
    [Fact]
    public void AnAmbientChapterCannotResolveAnAmbiguity_ButTypingItsPositionCan()
    {
        var povNamed = new[]
        {
            new BookArtifactSelector.ChapterRef(0, "אילון"),
            new BookArtifactSelector.ChapterRef(1, "רוני"),
            new BookArtifactSelector.ChapterRef(2, "אילון"),
            new BookArtifactSelector.ChapterRef(3, "רוני")
        };

        // What a chip tap sends: the same sentence, with one candidate as the ambient key.
        var tapped = BookArtifactSelector.Select(
            "מה קורה בפרק של רוני?", povNamed, register: null, ambientChapterOrder: 3);

        Assert.Equal(new[] { 1, 3 }, tapped.ChapterOrders);          // both candidates, unchanged
        // The key was never consulted.
        Assert.Equal(BookArtifactSelector.AmbientChapterMatch.None, tapped.AmbientMatch);
        Assert.Null(tapped.AmbientChapterOrder);
        Assert.Single(tapped.AmbiguousChapterNumbers);               // so the note fires again

        // What the note tells the author to do instead: name the position. Order 1 is the note's
        // "chapter 2", and it resolves alone.
        var typed = BookArtifactSelector.Select("מה קורה בפרק 2?", povNamed, register: null);

        Assert.Equal(new[] { 1 }, typed.ChapterOrders);
        Assert.Equal(new[] { 1 }, typed.EscalationChapterOrders);
        Assert.Empty(typed.AmbiguousChapterNumbers);
    }

    /// <summary>
    /// Two different titles matching one question is a two-chapter question, not an ambiguity: the rule
    /// is keyed on the title STRING, not the match count, or "compare X and Y" would carry neither
    /// chapter's prose.
    /// </summary>
    [Fact]
    public void TwoDifferentTitles_ResolveToTwoChapters_AndStillEscalate()
    {
        var distinct = new[]
        {
            new BookArtifactSelector.ChapterRef(0, "האי הנעלם"),
            new BookArtifactSelector.ChapterRef(1, "המגדלור האבוד"),
            new BookArtifactSelector.ChapterRef(2, "הסערה השקטה")
        };

        var keys = BookArtifactSelector.Select(
            "השווה בין האי הנעלם לבין המגדלור האבוד", distinct, register: null);

        Assert.Equal(new[] { 0, 1 }, keys.ChapterOrders);
        Assert.Equal(new[] { 0, 1 }, keys.EscalationChapterOrders);
        Assert.Empty(keys.AmbiguousChapterNumbers);
    }

    /// <summary>
    /// At the ends of the book exactly one candidate is real, so no answer acquires a hedge it has no
    /// reason for. "chapter 8" on an 8-chapter book (orders 0 to 7) can only mean order 7; "chapter 0"
    /// can only mean order 0.
    /// </summary>
    [Theory]
    [InlineData("what happens in chapter 8?", new[] { 7 })]
    [InlineData("what happens in chapter 0?", new[] { 0 })]
    public void AChapterNumberWithOneRealCandidate_RecordsNoAmbiguity(string question, int[] expectedOrders)
    {
        var keys = BookArtifactSelector.Select(question, Chapters(8), register: null);

        Assert.Equal(expectedOrders, keys.ChapterOrders);
        Assert.Empty(keys.AmbiguousChapterNumbers);
    }

    /// <summary>
    /// The note is computed from the SURVIVING blocks, not the selector's intent: naming a chapter the
    /// trimmer dropped would be a statement about the prompt that the prompt contradicts, the same rule
    /// that makes the acceptable citation set a function of the surviving blocks.
    /// </summary>
    [Fact]
    public void TheNote_IsEmittedOnlyWhenBothCandidatesActuallyRode()
    {
        var both = new[]
        {
            Block(BookArtifactKind.ChapterText, "chapter-text:4"),
            Block(BookArtifactKind.ChapterText, "chapter-text:5")
        };
        var one = new[] { Block(BookArtifactKind.ChapterText, "chapter-text:5") };

        var withBoth = BookArtifactBlocks.ChapterNumberNote("en", Ambiguity(5, 4, 5), both);
        Assert.NotNull(withBoth);
        // Stated in the AUTHOR's numbering (orders 4 and 5 are their chapters 5 and 6), because the model
        // is told to carry this line into its answer.
        Assert.Contains("2 chapters of this book are named chapter 5", withBoth!, StringComparison.Ordinal);
        Assert.Contains("the briefs below cover 2 of them (chapters 5 and 6)", withBoth, StringComparison.Ordinal);
        Assert.Contains(
            "answer from those, say which chapters you are describing and that other chapters share the " +
            "name, and offer to narrow to one",
            withBoth, StringComparison.Ordinal);

        Assert.Null(BookArtifactBlocks.ChapterNumberNote("en", Ambiguity(5, 4, 5), one));
        Assert.Null(BookArtifactBlocks.ChapterNumberNote(
            "en", Array.Empty<BookArtifactSelector.ChapterReferenceAmbiguity>(), both));
        Assert.Null(BookArtifactBlocks.ChapterNumberNote(
            "en", Ambiguity(5, 4, 5), Array.Empty<BookArtifactBlock>()));
    }

    /// <summary>
    /// A brief and an author summary count as the chapter having ridden, exactly as the raw text does:
    /// the ambiguity is about which CHAPTER the number meant, not about which artifact answered.
    /// A non-chapter ref never satisfies it, which is the trap a prefix-only test would fall into.
    /// </summary>
    [Fact]
    public void EveryChapterKeyedRefCounts_AndNonChapterRefsDoNot()
    {
        var briefs = new[]
        {
            Block(BookArtifactKind.ChapterBrief, "chapter-brief:4"),
            Block(BookArtifactKind.AuthorSummary, "chapter-summary:5")
        };
        Assert.NotNull(BookArtifactBlocks.ChapterNumberNote("en", Ambiguity(5, 4, 5), briefs));

        var notChapters = new[]
        {
            Block(BookArtifactKind.Status, "status:review"),
            Block(BookArtifactKind.Register, "register"),
            Block(BookArtifactKind.Finding, "finding:" + Guid.Empty.ToString("D"))
        };
        Assert.Null(BookArtifactBlocks.ChapterNumberNote("en", Ambiguity(5, 4, 5), notChapters));
    }

    /// <summary>
    /// The cap on an 8-way collision. An unbounded " and "-chain reads as a broken list, and "5 and 3
    /// more" could parse as the pair "5 and 3", in a line the model carries into the answer. All 8
    /// candidates ride, so <c>MaxNamedAmbiguityCandidates</c> (5) caps the list at the author's chapters
    /// 1-5 and the tail states the remaining <c>8 - 5 == 3</c> as a separate clause after a comma.
    /// </summary>
    /// <remarks>The cap, the join and the tail are written per language. The Hebrew row also pins what a
    /// half-localized note gets wrong: the reference reads "פרק 1", not the selector's English literal
    /// "chapter 1", and the list joins with "ו-", not " and ".</remarks>
    [Theory]
    [InlineData("en",
        "8 chapters of this book are named chapter 1, and the briefs below cover 8 of them " +
        "(chapters 1, 2, 3, 4 and 5, and 3 more); answer from those, say which chapters you are " +
        "describing and that other chapters share the name, and offer to narrow to one.")]
    [InlineData("he",
        "8 פרקים בספר הזה נקראים פרק 1, והתקצירים שלמטה מכסים 8 מהם (פרקים 1, 2, 3, 4 ו-5, ועוד 3 פרקים); " +
        "ענה מתוכם, אמור על אילו פרקים אתה מדבר ושיש בספר פרקים נוספים באותו שם, והצע לצמצם לפרק אחד.")]
    public void TheNote_CapsAnEightWayCollision_AndStatesTheOverflowSeparately(
        string language, string expected)
    {
        var blocks = Enumerable.Range(0, 8)
            .Select(order => Block(BookArtifactKind.ChapterBrief, $"chapter-brief:{order}"))
            .ToArray();

        var note = BookArtifactBlocks.ChapterNumberNote(language, Ambiguity(1, 0, 1, 2, 3, 4, 5, 6, 7), blocks);

        Assert.NotNull(note);
        Assert.Equal(expected, note);
    }

    /// <summary>
    /// Overflow == 1: the cap is 5, so six candidates is the first collision with a tail at all, and the
    /// singular is its own branch.
    ///
    /// <para>Pinned byte for byte in both languages, not by a substring: the hazard is a disagreement
    /// BETWEEN adjacent words ("and 1 others"), which a Contains on the numeral alone passes.</para>
    /// </summary>
    [Theory]
    [InlineData("en",
        "6 chapters of this book are named chapter 1, and the briefs below cover 6 of them " +
        "(chapters 1, 2, 3, 4 and 5, and 1 more); answer from those, say which chapters you are " +
        "describing and that other chapters share the name, and offer to narrow to one.")]
    [InlineData("he",
        "6 פרקים בספר הזה נקראים פרק 1, והתקצירים שלמטה מכסים 6 מהם (פרקים 1, 2, 3, 4 ו-5, ועוד פרק אחד); " +
        "ענה מתוכם, אמור על אילו פרקים אתה מדבר ושיש בספר פרקים נוספים באותו שם, והצע לצמצם לפרק אחד.")]
    public void TheOverflowTail_AgreesWithItsOwnNumber_AtOne(string language, string expected)
    {
        var blocks = Enumerable.Range(0, 6)
            .Select(order => Block(BookArtifactKind.ChapterBrief, $"chapter-brief:{order}"))
            .ToArray();

        var note = BookArtifactBlocks.ChapterNumberNote(language, Ambiguity(1, 0, 1, 2, 3, 4, 5), blocks);

        // VACUITY GUARD: six candidates against a cap of five is what makes the overflow exactly 1, so the
        // row below is the singular cell and not a re-run of the plural one.
        Assert.NotNull(note);
        Assert.Equal(expected, note);
    }

    /// <summary>
    /// The tail at 1, 2 and 13, with its closing parenthesis: the tail is the last thing inside the
    /// parenthetical, so including <c>);</c> pins its position too. 2 is the first plural and 13 checks
    /// Hebrew's plural noun is not re-derived per magnitude.
    /// </summary>
    [Theory]
    [InlineData("en", 6, ", and 1 more);")]
    [InlineData("en", 7, ", and 2 more);")]
    [InlineData("en", 18, ", and 13 more);")]
    [InlineData("he", 6, ", ועוד פרק אחד);")]
    [InlineData("he", 7, ", ועוד 2 פרקים);")]
    [InlineData("he", 18, ", ועוד 13 פרקים);")]
    public void TheOverflowTail_RendersItsNoun_AtEveryMagnitude(
        string language, int candidates, string expectedTail)
    {
        var blocks = Enumerable.Range(0, candidates)
            .Select(order => Block(BookArtifactKind.ChapterBrief, $"chapter-brief:{order}"))
            .ToArray();

        var note = BookArtifactBlocks.ChapterNumberNote(
            language, Ambiguity(1, Enumerable.Range(0, candidates).ToArray()), blocks);

        Assert.NotNull(note);
        Assert.Contains(expectedTail, note!, StringComparison.Ordinal);
    }

    /// <summary>
    /// A shared title is not re-rendered, in either language. The number half of the note is a FRAME the
    /// renderer owns, said in the answer's language; the title is the book's own DATA and rides exactly
    /// as the selector resolved it, so an English answer about a Hebrew book quotes the Hebrew title.
    /// </summary>
    [Theory]
    [InlineData("en",
        "2 chapters of this book are named \"רוני\", and the briefs below cover 2 of them " +
        "(chapters 3 and 8); answer from those, say which chapters you are describing and that other " +
        "chapters share the name, and offer to narrow to one.")]
    [InlineData("he",
        "2 פרקים בספר הזה נקראים \"רוני\", והתקצירים שלמטה מכסים 2 מהם (פרקים 3 ו-8); ענה מתוכם, אמור " +
        "על אילו פרקים אתה מדבר ושיש בספר פרקים נוספים באותו שם, והצע לצמצם לפרק אחד.")]
    public void TheNote_KeepsASharedTitleVerbatim_AndSaysTheRestInTheAnswersLanguage(
        string language, string expected)
    {
        var blocks = new[]
        {
            Block(BookArtifactKind.ChapterText, "chapter-text:2"),
            Block(BookArtifactKind.ChapterText, "chapter-text:7")
        };

        var note = BookArtifactBlocks.ChapterNumberNote(
            language,
            new[] { new BookArtifactSelector.ChapterReferenceAmbiguity("\"רוני\"", new[] { 2, 7 }) },
            blocks);

        Assert.Equal(expected, note);
    }

    /// <summary>
    /// The total is every chapter that bears the name, not the number that rode. The note is the only
    /// place the model learns it: the chapters that did not survive composition are missing from the
    /// BOOK section, so an answer from the briefs alone would read as complete when it is not.
    ///
    /// <para>The two numbers must differ in the fixture (nineteen chapters titled "רוני", six briefs
    /// surviving) or a note printing either would pass. The third row parameter is what the rode count
    /// would produce, asserted absent.</para>
    /// </summary>
    [Theory]
    [InlineData("en",
        "19 chapters of this book are named \"רוני\", and the briefs below cover 6 of them " +
        "(chapters 1, 2, 3, 4 and 5, and 1 more); answer from those, say which chapters you are " +
        "describing and that other chapters share the name, and offer to narrow to one.",
        "6 chapters of this book are named")]
    [InlineData("he",
        "19 פרקים בספר הזה נקראים \"רוני\", והתקצירים שלמטה מכסים 6 מהם (פרקים 1, 2, 3, 4 ו-5, ועוד פרק " +
        "אחד); ענה מתוכם, אמור על אילו פרקים אתה מדבר ושיש בספר פרקים נוספים באותו שם, והצע לצמצם לפרק אחד.",
        "6 פרקים בספר הזה נקראים")]
    public void TheNote_StatesTheTotalThatBearTheName_NotTheNumberThatRode(
        string language, string expected, string theRodeCountMisusedAsTheTotal)
    {
        // Six briefs survived; nineteen chapters claim the title.
        var blocks = Enumerable.Range(0, 6)
            .Select(order => Block(BookArtifactKind.ChapterBrief, $"chapter-brief:{order}"))
            .ToArray();
        var ambiguity = new[]
        {
            new BookArtifactSelector.ChapterReferenceAmbiguity(
                "\"רוני\"", Enumerable.Range(0, 19).ToArray())
        };

        var note = BookArtifactBlocks.ChapterNumberNote(language, ambiguity, blocks);

        // VACUITY GUARD: the two counts really are different on this fixture, so the row below can tell
        // "all the candidates" from "the ones that rode" and is not passing on a coincidence.
        Assert.Equal(19, ambiguity[0].CandidateOrders.Count);
        Assert.Equal(6, blocks.Length);

        Assert.NotNull(note);
        Assert.Equal(expected, note);
        Assert.DoesNotContain(theRodeCountMisusedAsTheTotal, note!, StringComparison.Ordinal);
    }

    /// <summary>
    /// The two clarify notes are localized too: the grounding clause puts a note's content in the
    /// author's answer, so an English note leaves the model a translation to do. The flat note carries
    /// no book data and is localized because it shares the channel, which holds one language policy.
    /// </summary>
    [Theory]
    [InlineData("en",
        "the question names chapter 40, which this book does not have (this book's chapters are numbered " +
        "1 to 8); say so and ask which chapter was meant.",
        "the question is about a chapter and no chapter was identified: none was named and none is open.")]
    [InlineData("he",
        "השאלה מציינת את פרק 40, שאינו קיים בספר הזה (פרקי הספר הזה ממוספרים מ-1 עד 8); אמור זאת ושאל " +
        "לאיזה פרק התכוונו.",
        "השאלה נוגעת לפרק ולא זוהה אף פרק: לא צוין פרק ואין פרק פתוח.")]
    public void TheTwoClarifyNotes_AreWrittenInTheAnswersLanguage(
        string language, string expectedOutOfRange, string expectedFlat)
    {
        var blocks = new[] { Block(BookArtifactKind.ChapterText, "chapter-text:0") };

        var outOfRange = BookArtifactBlocks.BookSectionNote(
            language,
            BookArtifactSelector.BookQuestionKeys.Empty with
            {
                NeedsChapterClarification = true,
                UnresolvedChapterNumbers = new[] { 40 },
                ChapterCount = 8
            },
            blocks);

        var flat = BookArtifactBlocks.BookSectionNote(
            language,
            BookArtifactSelector.BookQuestionKeys.Empty with
            {
                NeedsChapterClarification = true,
                UnresolvedChapterNumbers = Array.Empty<int>(),
                ChapterCount = 8
            },
            blocks);

        Assert.Equal(expectedOutOfRange, outOfRange);
        Assert.Equal(expectedFlat, flat);
    }

    /// <summary>
    /// The language is the ANSWER's, not the book's, pinned on a Hebrew book answered in English:
    /// <c>BookChatContextReader</c> reads artifacts in <c>BaselineLanguageResolver.Normalize(book.Language)</c>
    /// while the answer's language comes from <c>ChatLanguage.Detect</c>. Keying the note on the book
    /// would put a Hebrew sentence in an English answer; the Hebrew TITLE proves the book is Hebrew.
    /// </summary>
    [Fact]
    public void TheNoteFollowsTheAnswersLanguage_EvenWhenTheBooksOwnDataIsHebrew()
    {
        var blocks = new[]
        {
            Block(BookArtifactKind.ChapterText, "chapter-text:2"),
            Block(BookArtifactKind.ChapterText, "chapter-text:7")
        };
        var ambiguity = new[]
        {
            new BookArtifactSelector.ChapterReferenceAmbiguity("\"רוני\"", new[] { 2, 7 })
        };

        var english = BookArtifactBlocks.ChapterNumberNote("en", ambiguity, blocks);
        var hebrew = BookArtifactBlocks.ChapterNumberNote("he", ambiguity, blocks);

        Assert.Contains(
            "2 chapters of this book are named", english!, StringComparison.Ordinal);
        Assert.Contains(
            "2 פרקים בספר הזה נקראים", hebrew!, StringComparison.Ordinal);

        // The whole frame follows the answer, not just its opening: the closing instruction is localized
        // too, and an English arm that had leaked into the Hebrew note would show up here first.
        Assert.Contains("offer to narrow to one", english, StringComparison.Ordinal);
        Assert.Contains("והצע לצמצם לפרק אחד", hebrew, StringComparison.Ordinal);

        // The book's own title is in the note either way: it is data, not frame.
        Assert.Contains("\"רוני\"", english, StringComparison.Ordinal);
        Assert.Contains("\"רוני\"", hebrew, StringComparison.Ordinal);
    }

    /// <summary>
    /// The note reaches the prompt, in the BOOK section where the rule can act on it. Composed through
    /// the real budget loop, where the note is derived, because a note computed against the pre-trim
    /// block list would be stale.
    /// </summary>
    [Theory]
    [InlineData("en", "Note: 2 chapters of this book are named chapter 5, and the briefs below cover " +
                      "2 of them (chapters 5 and 6)")]
    [InlineData("he", "Note: 2 פרקים בספר הזה נקראים פרק 5, והתקצירים שלמטה מכסים 2 מהם (פרקים 5 ו-6)")]
    public void TheNote_ReachesTheComposedInstruction_UnderTheBookMarker(string language, string expected)
    {
        var blocks = new[]
        {
            Block(BookArtifactKind.Status, "status:review"),
            Block(BookArtifactKind.ChapterText, "chapter-text:4"),
            Block(BookArtifactKind.ChapterText, "chapter-text:5")
        };

        var withNote = ProductChatBudget.Compose(
            language, new[] { Guide() }, Array.Empty<ProductChatTurn>(), "q",
            budgetTokens: 100_000, blocks, "Salt and Rope",
            BookArtifactSelector.BookQuestionKeys.Empty with
            {
                ChapterOrders = new[] { 4, 5 },
                AmbiguousChapterNumbers = Ambiguity(5, 4, 5)
            });

        var withoutNote = ProductChatBudget.Compose(
            language, new[] { Guide() }, Array.Empty<ProductChatTurn>(), "q",
            budgetTokens: 100_000, blocks, "Salt and Rope");

        // The note reaches the instruction in the ANSWER's language: the Hebrew row proves the
        // localization survives composition, not just the renderer.
        Assert.Contains(expected, withNote.Instruction, StringComparison.Ordinal);
        Assert.DoesNotContain("Note: ", withoutNote.Instruction, StringComparison.Ordinal);

        // It sits inside the BOOK section, where the rule that governs it says it does.
        var bookAt = withNote.Instruction.IndexOf(ProductChatPrompt.BookMarker, StringComparison.Ordinal);
        var noteAt = withNote.Instruction.IndexOf("Note: ", StringComparison.Ordinal);
        Assert.True(bookAt >= 0 && noteAt > bookAt, "the note must sit inside the BOOK section");
    }

    /// <summary>
    /// The rule that makes the note sayable is in both languages. It is conditional on the note existing,
    /// so an unambiguous chapter question carries no hedge.
    /// </summary>
    [Theory]
    [InlineData("en", "A note in the BOOK section about what the question could have meant belongs in the answer")]
    [InlineData("he", "הערה במקטע הספר על מה שהשאלה יכלה להתכוון אליו שייכת לתשובה")]
    public void TheRule_MakesTheAmbiguitySayable(string language, string clause)
        => Assert.Contains(clause, ProductChatPrompt.SystemMessage(language, bookAware: true),
                           StringComparison.Ordinal);

    /// <summary>
    /// End to end: a question naming a chapter this book does not have resolves to
    /// <c>UnresolvedChapterNumbers</c> through <see cref="BookArtifactSelector.Select"/>, and
    /// <see cref="BookArtifactBlocks.BookSectionNote"/> turns that into a note naming BOTH the missed
    /// number and the book's actual range.
    /// </summary>
    [Fact]
    public void AnOutOfRangeChapterNumber_NamesTheMissAndTheRange_EndToEnd()
    {
        var titled = new List<BookArtifactSelector.ChapterRef>();
        for (var i = 1; i <= 8; i++) titled.Add(new BookArtifactSelector.ChapterRef(i - 1, $"פרק {i}"));

        var keys = BookArtifactSelector.Select("מה קורה בפרק 40?", titled, register: null);

        Assert.Equal(new[] { 40 }, keys.UnresolvedChapterNumbers);
        Assert.True(keys.NeedsChapterClarification);
        Assert.Equal(8, keys.ChapterCount);

        // The question is Hebrew, so the ANSWER and the note are Hebrew. The language comes from the
        // detector production uses, not a hard-coded "he", so nothing picks it twice.
        var language = ChatLanguage.Detect("מה קורה בפרק 40?");
        Assert.Equal("he", language);

        var note = BookArtifactBlocks.BookSectionNote(
            language, keys, new[] { Block(BookArtifactKind.ChapterText, "chapter-text:0") });

        Assert.Contains("השאלה מציינת את פרק 40, שאינו קיים בספר הזה", note, StringComparison.Ordinal);
        Assert.Contains("פרקי הספר הזה ממוספרים מ-1 עד 8", note, StringComparison.Ordinal);

        // And the same selection answered in English says the same two things in English.
        var englishNote = BookArtifactBlocks.BookSectionNote(
            "en", keys, new[] { Block(BookArtifactKind.ChapterText, "chapter-text:0") });

        Assert.Contains(
            "the question names chapter 40, which this book does not have",
            englishNote, StringComparison.Ordinal);
        Assert.Contains("this book's chapters are numbered 1 to 8", englishNote, StringComparison.Ordinal);
    }

    /// <summary>
    /// An unresolved chapter number picks the out-of-range note over the flat "no chapter identified"
    /// one, though both are gated on the SAME <c>NeedsChapterClarification</c> flag: the tie-break is
    /// <c>UnresolvedChapterNumbers.Count</c>.
    /// </summary>
    [Fact]
    public void BookSectionNote_PrefersTheOutOfRangeNote_OverTheFlatOne_WhenANumberMissed()
    {
        var blocks = new[] { Block(BookArtifactKind.ChapterText, "chapter-text:0") };

        var namedButMissing = BookArtifactSelector.BookQuestionKeys.Empty with
        {
            NeedsChapterClarification = true,
            UnresolvedChapterNumbers = new[] { 40 },
            ChapterCount = 8
        };
        var outOfRangeNote = BookArtifactBlocks.BookSectionNote("en", namedButMissing, blocks);
        Assert.Equal(BookArtifactBlocks.OutOfRangeChapterNote("en", new[] { 40 }, 8), outOfRangeNote);

        var noneNamed = BookArtifactSelector.BookQuestionKeys.Empty with
        {
            NeedsChapterClarification = true,
            UnresolvedChapterNumbers = Array.Empty<int>(),
            ChapterCount = 8
        };
        var flatNote = BookArtifactBlocks.BookSectionNote("en", noneNamed, blocks);
        Assert.Equal(BookArtifactBlocks.NoChapterIdentifiedNote("en"), flatNote);
    }

    /// <summary>
    /// A question that names two out-of-range chapters gets one note naming both, ascending whatever
    /// order they arrived in: "chapters 40 and 41", never "41 and 40". The noun is plural here and
    /// singular on the one-number row above.
    /// </summary>
    [Fact]
    public void BookSectionNote_JoinsMultipleMissedChapterNumbers_Ascending()
    {
        var keys = BookArtifactSelector.BookQuestionKeys.Empty with
        {
            NeedsChapterClarification = true,
            UnresolvedChapterNumbers = new[] { 41, 40 },
            ChapterCount = 8
        };

        var note = BookArtifactBlocks.BookSectionNote(
            "en", keys, new[] { Block(BookArtifactKind.ChapterText, "chapter-text:0") });

        Assert.Contains(
            "the question names chapters 40 and 41, which this book does not have",
            note, StringComparison.Ordinal);

        // Hebrew prefixes its conjunction to the numeral, so the join is written per language.
        var hebrew = BookArtifactBlocks.BookSectionNote(
            "he", keys, new[] { Block(BookArtifactKind.ChapterText, "chapter-text:0") });

        Assert.Contains("השאלה מציינת את פרקים 40 ו-41, שאינם קיימים", hebrew, StringComparison.Ordinal);
    }

    /// <summary>
    /// Three missed numbers get the list join ("40, 41 and 42"), not a flat and-chain that reads as a
    /// broken list. Reachable: three chapter words in one question produce three numbers, and on a book
    /// that has none of them the clarify flag fires. Two numbers render identically under either join,
    /// so only a three-number row tells them apart.
    /// </summary>
    [Fact]
    public void BookSectionNote_JoinsThreeMissedChapterNumbers_AsAList()
    {
        var chapters = Chapters(8);
        var keys = BookArtifactSelector.Select(
            "what happens in chapter 40, in chapter 41 and in chapter 42?", chapters, register: null);

        // VACUITY GUARD: the question really did produce three missed numbers through the real selector,
        // so the rendering below is the shape a reachable turn produces and not a hand-built record.
        Assert.Equal(new[] { 40, 41, 42 }, keys.UnresolvedChapterNumbers);
        Assert.True(keys.NeedsChapterClarification);

        var blocks = new[] { Block(BookArtifactKind.ChapterText, "chapter-text:0") };

        Assert.Contains(
            "the question names chapters 40, 41 and 42, which this book does not have",
            BookArtifactBlocks.BookSectionNote("en", keys, blocks), StringComparison.Ordinal);

        Assert.Contains(
            "השאלה מציינת את פרקים 40, 41 ו-42",
            BookArtifactBlocks.BookSectionNote("he", keys, blocks), StringComparison.Ordinal);
    }

    /// <summary>
    /// The noun agrees with the list, pinned byte for byte on both sides of the count branch: the join
    /// tests above assert only the SEPARATOR and pass on either noun.
    ///
    /// <para>Hebrew carries agreement one word further ("שאינם קיימים" for a list), so the plural row
    /// asserts the relative clause too; English's "which this book does not have" is number-neutral and
    /// identical on both rows by design.</para>
    /// </summary>
    [Theory]
    [InlineData("en", new[] { 40 },
        "the question names chapter 40, which this book does not have (this book's chapters are " +
        "numbered 1 to 8); say so and ask which chapter was meant.")]
    [InlineData("en", new[] { 41, 40 },
        "the question names chapters 40 and 41, which this book does not have (this book's chapters are " +
        "numbered 1 to 8); say so and ask which chapter was meant.")]
    [InlineData("he", new[] { 40 },
        "השאלה מציינת את פרק 40, שאינו קיים בספר הזה (פרקי הספר הזה ממוספרים מ-1 עד 8); אמור זאת ושאל " +
        "לאיזה פרק התכוונו.")]
    [InlineData("he", new[] { 41, 40 },
        "השאלה מציינת את פרקים 40 ו-41, שאינם קיימים בספר הזה (פרקי הספר הזה ממוספרים מ-1 עד 8); אמור " +
        "זאת ושאל לאיזה פרק התכוונו.")]
    public void TheOutOfRangeNote_AgreesItsNounWithTheNumberOfMissedChapters(
        string language, int[] missed, string expected)
        => Assert.Equal(expected, BookArtifactBlocks.OutOfRangeChapterNote(language, missed, 8));

    // The note clause DEFERS to the note instead of enumerating shapes, so a note's wording can change
    // without the clause changing. These tests pin the ASSEMBLY: both languages carry the clause, neither
    // the answer-for-one wording, and each note shape reaches the instruction verbatim.

    /// <summary>The note shapes <see cref="BookArtifactBlocks.BookSectionNote"/> can put under the BOOK
    /// marker, each with the blocks it needs to survive to the composed instruction. Keyed by name because
    /// <c>InlineData</c> cannot carry a keys record. The expected note is spelled out per language: one
    /// computed by <c>BookSectionNote</c> would pass whatever the renderer emitted.</summary>
    private static (BookArtifactSelector.BookQuestionKeys Keys, BookArtifactBlock[] Blocks, string Note)
        NoteShape(string shape, string language) => (shape, hebrew: language == "he") switch
    {
        // (1a) A NUMBER borne by two chapters. Orders 4 and 5 are the author's chapters 5 and 6.
        ("number-ambiguity", var he) => (
            BookArtifactSelector.BookQuestionKeys.Empty with
            {
                ChapterOrders = new[] { 4, 5 },
                AmbiguousChapterNumbers = Ambiguity(5, 4, 5)
            },
            new[]
            {
                Block(BookArtifactKind.ChapterText, "chapter-text:4"),
                Block(BookArtifactKind.ChapterText, "chapter-text:5")
            },
            he
                ? "2 פרקים בספר הזה נקראים פרק 5, והתקצירים שלמטה מכסים 2 מהם (פרקים 5 ו-6); ענה מתוכם, " +
                  "אמור על אילו פרקים אתה מדבר ושיש בספר פרקים נוספים באותו שם, והצע לצמצם לפרק אחד."
                : "2 chapters of this book are named chapter 5, and the briefs below cover 2 of them " +
                  "(chapters 5 and 6); answer from those, say which chapters you are describing and that " +
                  "other chapters share the name, and offer to narrow to one."),

        // (1b) A TITLE borne by two chapters.
        ("title-ambiguity", var he) => (
            BookArtifactSelector.BookQuestionKeys.Empty with
            {
                ChapterOrders = new[] { 2, 7 },
                AmbiguousChapterNumbers = new[]
                {
                    new BookArtifactSelector.ChapterReferenceAmbiguity("\"רוני\"", new[] { 2, 7 })
                }
            },
            new[]
            {
                Block(BookArtifactKind.ChapterText, "chapter-text:2"),
                Block(BookArtifactKind.ChapterText, "chapter-text:7")
            },
            he
                ? "2 פרקים בספר הזה נקראים \"רוני\", והתקצירים שלמטה מכסים 2 מהם (פרקים 3 ו-8); ענה " +
                  "מתוכם, אמור על אילו פרקים אתה מדבר ושיש בספר פרקים נוספים באותו שם, והצע לצמצם לפרק אחד."
                : "2 chapters of this book are named \"רוני\", and the briefs below cover 2 of them " +
                  "(chapters 3 and 8); answer from those, say which chapters you are describing and that " +
                  "other chapters share the name, and offer to narrow to one."),

        // (2) THE BARE NOTE: it states what is unclear and asks for nothing, so the clause's second half
        // supplies the instruction.
        ("no-chapter-identified", var he) => (
            BookArtifactSelector.BookQuestionKeys.Empty with
            {
                NeedsChapterClarification = true,
                UnresolvedChapterNumbers = Array.Empty<int>(),
                ChapterCount = 8
            },
            new[] { Block(BookArtifactKind.ChapterText, "chapter-text:0") },
            he
                ? "השאלה נוגעת לפרק ולא זוהה אף פרק: לא צוין פרק ואין פרק פתוח."
                : "the question is about a chapter and no chapter was identified: none was named and " +
                  "none is open."),

        // (3) A number the book does not have; the note carries its own instruction.
        ("out-of-range", var he) => (
            BookArtifactSelector.BookQuestionKeys.Empty with
            {
                NeedsChapterClarification = true,
                UnresolvedChapterNumbers = new[] { 40 },
                ChapterCount = 8
            },
            new[] { Block(BookArtifactKind.ChapterText, "chapter-text:0") },
            he
                ? "השאלה מציינת את פרק 40, שאינו קיים בספר הזה (פרקי הספר הזה ממוספרים מ-1 עד 8); אמור " +
                  "זאת ושאל לאיזה פרק התכוונו."
                : "the question names chapter 40, which this book does not have (this book's chapters " +
                  "are numbered 1 to 8); say so and ask which chapter was meant."),

        _ => throw new ArgumentOutOfRangeException(nameof(shape), shape, "unknown note shape")
    };

    /// <summary>The clause, per language: defer to the note, and ask only where the note itself says no
    /// step.</summary>
    private const string DeferringClauseEn =
        "A note in the BOOK section about what the question could have meant belongs in the answer: do " +
        "what the note says, and where it does not say what to do, ask about what remains unclear " +
        "before answering about a particular chapter.";

    private const string DeferringClauseHe =
        "הערה במקטע הספר על מה שהשאלה יכלה להתכוון אליו שייכת לתשובה: עשה מה שההערה אומרת, וכאשר היא " +
        "אינה אומרת מה לעשות, שאל על מה שנותר לא ברור לפני שתענה על פרק מסוים.";

    /// <summary>Wording that must not appear anywhere in the composed instruction: it tells the model to
    /// answer for one candidate, picked by sort order, while the note tells it to answer from all and
    /// disclose the scope.</summary>
    private const string AnswerForOneEn = "say which one you answered for";
    private const string AnswerForOneHe = "אמור על איזה פרק ענית";

    /// <summary>
    /// The composed instruction never tells the model to answer for one candidate, in either language,
    /// on a turn carrying any note shape. Asserted on the composed instruction because that is where the
    /// clause and the note meet; neither half alone shows a collision.
    /// </summary>
    [Theory]
    [InlineData("en", "number-ambiguity")]
    [InlineData("en", "title-ambiguity")]
    [InlineData("en", "no-chapter-identified")]
    [InlineData("en", "out-of-range")]
    [InlineData("he", "number-ambiguity")]
    [InlineData("he", "title-ambiguity")]
    [InlineData("he", "no-chapter-identified")]
    [InlineData("he", "out-of-range")]
    public void TheNoteClause_DefersToTheNote_AndNeverAnswersForOneCandidate(string language, string shape)
    {
        var (keys, blocks, note) = NoteShape(shape, language);

        var composed = ProductChatBudget.Compose(
            language, new[] { Guide() }, Array.Empty<ProductChatTurn>(), "q",
            budgetTokens: 100_000, blocks, "Salt and Rope", keys);

        var clause = language == "he" ? DeferringClauseHe : DeferringClauseEn;
        var answerForOne = language == "he" ? AnswerForOneHe : AnswerForOneEn;

        // VACUITY GUARD: the note really did reach this instruction, so the two assertions below are
        // about a turn where the clause has something to govern and not about an empty BOOK section.
        Assert.Contains("Note: " + note, composed.Instruction, StringComparison.Ordinal);

        Assert.DoesNotContain(answerForOne, composed.Instruction, StringComparison.Ordinal);
        Assert.Contains(clause, composed.Instruction, StringComparison.Ordinal);
    }

    /// <summary>
    /// The same two facts at the prompt constant, so the pin does not depend on a book-scoped turn being
    /// composable. <see cref="ProductChatComposedSystemSlotTests"/> holds the whole message byte for
    /// byte; this pins the one clause the notes are contracted to.
    /// </summary>
    [Theory]
    [InlineData("en", DeferringClauseEn, AnswerForOneEn)]
    [InlineData("he", DeferringClauseHe, AnswerForOneHe)]
    public void TheNoteClause_IsInBothLanguages_AndTheOldWordingIsGone(
        string language, string clause, string answerForOne)
    {
        var message = ProductChatPrompt.SystemMessage(language, bookAware: true);

        Assert.DoesNotContain(answerForOne, message, StringComparison.Ordinal);
        Assert.Contains(clause, message, StringComparison.Ordinal);
    }

    private static IReadOnlyList<BookArtifactSelector.ChapterRef> Chapters(int count)
        => Enumerable.Range(0, count)
            .Select(i => new BookArtifactSelector.ChapterRef(i, $"Chapter title {i}"))
            .ToList();

    /// <summary>One recorded ambiguity: the number the author wrote, and the orders that claim it. The
    /// number rides in the third slot as well as inside the English literal, as the selector records
    /// it, so the note can render it in the answer's language.</summary>
    private static IReadOnlyList<BookArtifactSelector.ChapterReferenceAmbiguity> Ambiguity(
        int number, params int[] candidateOrders)
        => new[]
        {
            new BookArtifactSelector.ChapterReferenceAmbiguity($"chapter {number}", candidateOrders, number)
        };

    private static GuideDocument Guide(string id = "export", string lang = "en")
        => new(id, "stage", "author", "2026-01-01", lang, $"50-{id}.{lang}.md", 50,
               new[] { "# Export" }, $"Body of {id}.");

    private static BookArtifactBlock Block(
        BookArtifactKind kind, string reference, string text = "artifact text", double rank = 0)
        => new(kind, new[] { reference }, $"=== ARTIFACT ref={reference} ===\n{text}", rank);

    private static BookSummaryStatus Summary(
        int total = 10, int built = 10, int stale = 0, bool hasSummary = true, bool covers = true)
        => new()
        {
            TotalChapters = total, BuiltChapters = built, StaleCount = stale,
            HasSummary = hasSummary, SummaryCoversBuiltChapters = covers, Language = "he"
        };

    private static BookReviewStatus Review(
        bool hasBriefs = true, bool hasReview = true, bool stale = false,
        int findings = 9, int open = 4, int resolved = 3)
        => new()
        {
            HasBriefs = hasBriefs, HasReview = hasReview, StaleVsBriefs = stale,
            FindingCount = findings, OpenFindingCount = open, ResolvedFindingCount = resolved,
            ChaptersReviewed = 10, ChaptersTotal = 10, Language = "he"
        };

    private static BookStyleBaselineStatus Baseline(bool has = true, int stale = 0)
        => new() { TotalChapters = 10, BuiltChapters = 10 - stale, StaleCount = stale, HasBaseline = has };
}
