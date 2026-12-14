using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Pagedraft.Api.Models;
using Pagedraft.Api.Models.Dtos;
using Pagedraft.Api.Services.Ai.Contracts;
using Pagedraft.Api.Services.Chat;
using Xunit;

namespace Pagedraft.Api.Tests;

/// <summary>
/// The ambient open chapter: how the selector reads a question while the author has a chapter open on
/// screen and the question says "this chapter", "the chapter" or "the last chapter".
///
/// <para>A BEHAVIOUR ROW SHOULD CARRY ITS OWN PRE-AMBIENT HALF. The ambient key is an argument, so the
/// paired call with no chapter open shows what the question does without it. A row that only showed the
/// ambient behaviour would prove the feature runs, not that it changes anything.</para>
///
/// <para>NO MODEL, NO GPU, NO NETWORK, NO DATABASE: the selector is pure and every input is a literal.
/// The ambient key reaching the READER and the clarify flag reaching the CLIENT and the prompt are pinned
/// in <c>ProductChatAmbientWireTests</c>; the database-backed half (id-to-order reconciliation, an
/// ambient chapter that excerpts) in <c>ProductChatBookRetrievalTests</c>. The "no offenders" sweep is
/// paired with vacuity guards, so an empty input cannot green it.</para>
/// </summary>
public class ProductChatAmbientChapterTests
{
    /// <summary>The owner's real question, verbatim. It names no chapter number and no title; the only
    /// thing that says WHICH chapter it is about is the chapter open on screen.</summary>
    private const string OwnersQuestion =
        "זה פרק שעבר עריכה אחרי שאמרו לי שהסתרה בו סכנה וחסרים קונפליקטים. האם עכשיו מרגישים אותם?";

    private static IReadOnlyList<BookArtifactSelector.ChapterRef> Chapters() => new[]
    {
        new BookArtifactSelector.ChapterRef(0, "The Arrival"),
        new BookArtifactSelector.ChapterRef(1, "פרק 2"),
        new BookArtifactSelector.ChapterRef(2, "Salt and Rope"),
        new BookArtifactSelector.ChapterRef(3, "המנעול השבור"),
        new BookArtifactSelector.ChapterRef(4, "Chapter 5"),
        new BookArtifactSelector.ChapterRef(5, "הפרידה"),
        new BookArtifactSelector.ChapterRef(6, "Low Tide"),
        new BookArtifactSelector.ChapterRef(7, "Last Light")
    };

    /// <summary>The owner's real book shape: ONE chapter, titled "פרק 28".</summary>
    private static IReadOnlyList<BookArtifactSelector.ChapterRef> SingleChapterBook() => new[]
    {
        new BookArtifactSelector.ChapterRef(0, "פרק 28")
    };

    private static CharacterRegister Register() => new()
    {
        Characters = new[]
        {
            new CharacterRegisterEntry
            {
                Name = "Miriam", Role = "protagonist", Gender = "female",
                Aliases = new[] { "Mimi" }, GenderConfirmed = true
            },
            new CharacterRegisterEntry { Name = "Dov", Role = "antagonist" },
            new CharacterRegisterEntry { Name = "אליהו", Aliases = new[] { "אליהו הזקן" } }
        }
    };

    /// <summary>The gate corpus's Hebrew register: the name its positional questions used.</summary>
    private static CharacterRegister HebrewRegister() => new()
    {
        Characters = new[] { new CharacterRegisterEntry { Name = "מירב", Role = "protagonist" } }
    };

    /// <summary>Selection with a chapter OPEN on screen.</summary>
    private static BookArtifactSelector.BookQuestionKeys WithAmbient(string question, int ambientOrder)
        => BookArtifactSelector.Select(question, Chapters(), Register(), ambientOrder);

    /// <summary>Selection with NOTHING open: the pre-ambient behaviour of the same question.</summary>
    private static BookArtifactSelector.BookQuestionKeys WithoutAmbient(string question)
        => BookArtifactSelector.Select(question, Chapters(), Register(), ambientChapterOrder: null);

    /// <summary>
    /// TIER 1. A deictic marker beside a location word resolves to the open chapter and escalates it on
    /// the same terms as an explicit reference, so the owner's question can reach the chapter's PROSE.
    /// Their question needs the prose: whether conflicts land after an edit is not answerable from a
    /// summary. The identical question with no chapter open resolves and escalates nothing.
    /// </summary>
    [Theory]
    [InlineData(OwnersQuestion, 0)]
    [InlineData("בפרק הזה יש מספיק מתח?", 3)]
    [InlineData("הפרק הזה מרגיש איטי לי", 3)]
    [InlineData("הפרק שאני עורך מרגיש איטי", 5)]
    [InlineData("Does the conflict land in this chapter?", 3)]
    [InlineData("Is the current chapter too slow?", 6)]
    public void ADeicticQuestion_ResolvesTheOpenChapter_AndEscalatesIt(string question, int open)
    {
        var keys = WithAmbient(question, open);

        Assert.Equal(new[] { open }, keys.ChapterOrders);
        Assert.Equal(new[] { open }, keys.EscalationChapterOrders);
        Assert.Equal(BookArtifactSelector.AmbientChapterMatch.Deictic, keys.AmbientMatch);
        Assert.Equal(open, keys.AmbientChapterOrder);
        Assert.True(keys.HasLocationCue);

        // THE ANTI-RULE: a resolved chapter never asks the author which chapter they meant.
        Assert.False(keys.NeedsChapterClarification);

        // WITH NOTHING OPEN the same question selects and escalates nothing, so the prose cannot reach the
        // prompt: the pre-ambient half of this row.
        var shipped = WithoutAmbient(question);
        Assert.Empty(shipped.ChapterOrders);
        Assert.Empty(shipped.EscalationChapterOrders);
    }

    /// <summary>
    /// THE MARKER IS MATCHED AGAINST THE RAW TEXT. <c>GuideSelector</c>'s stop list drops English "this"
    /// and Hebrew "זה"/"זו", so <c>Tokenize("this chapter")</c> and <c>Tokenize("the chapter")</c> are the
    /// SAME set and no token-based marker match can tell them apart. This pins the consequence rather than
    /// the mechanism: the two questions differ ONLY in the marker, and they resolve to different tiers.
    /// </summary>
    [Fact]
    public void TheMarkerWord_IsWhatSeparatesTier1FromTier3_ThoughTheTokenizerCannotSeeIt()
    {
        // "this chapter" and "the chapter" produce the SAME token set, so no token-based rule could tell
        // them apart...
        Assert.Equal(
            GuideSelector.Tokenize("what happens in the chapter").OrderBy(t => t, StringComparer.Ordinal),
            GuideSelector.Tokenize("what happens in this chapter").OrderBy(t => t, StringComparer.Ordinal));

        // ...and the Hebrew marker in the owner's own question is dropped by the same stop list.
        Assert.DoesNotContain("זה", GuideSelector.Tokenize(OwnersQuestion));

        // ...yet the marker decides the tier, because it is matched against the RAW question.
        Assert.Equal(
            BookArtifactSelector.AmbientChapterMatch.Deictic,
            WithAmbient("what happens in this chapter", 3).AmbientMatch);
        Assert.Equal(
            BookArtifactSelector.AmbientChapterMatch.BareNounAlone,
            WithAmbient("what happens in the chapter", 3).AmbientMatch);
        Assert.Equal(
            BookArtifactSelector.AmbientChapterMatch.Deictic,
            WithAmbient(OwnersQuestion, 0).AmbientMatch);
    }

    /// <summary>
    /// The clarifying question is the FALLBACK when nothing resolves, and only then. It is computed from
    /// the selection with NO model call, so the client can offer chapter chips instead of making the
    /// author retype the question.
    /// </summary>
    [Theory]
    [InlineData(OwnersQuestion)]
    [InlineData("בפרק הזה יש מספיק מתח?")]
    [InlineData("Does the conflict land in this chapter?")]
    [InlineData("Is the current chapter too slow?")]
    public void ADeicticQuestionWithNoChapterOpen_AsksWhichChapter(string question)
    {
        var keys = WithoutAmbient(question);

        Assert.Empty(keys.ChapterOrders);
        Assert.Empty(keys.EscalationChapterOrders);
        Assert.Equal(BookArtifactSelector.AmbientChapterMatch.None, keys.AmbientMatch);
        Assert.True(keys.NeedsChapterClarification);

        // VACUITY GUARD: the SAME question with a chapter open does not ask - so the flag is the ambient
        // key's absence and not a question shape that always asks.
        Assert.False(WithAmbient(question, 3).NeedsChapterClarification);
    }

    /// <summary>
    /// AN AMBIENT ORDER THIS BOOK DOES NOT HAVE IS NOT A CHAPTER. A stale client, or a chapter deleted
    /// since the editor loaded the book, must degrade to "nothing is open" and not to a selection of
    /// whatever order that number now names.
    /// </summary>
    [Fact]
    public void AnAmbientOrderOutsideTheBook_ResolvesNothing_AndFallsBackToAsking()
    {
        var keys = WithAmbient("Does the conflict land in this chapter?", 99);

        Assert.Empty(keys.ChapterOrders);
        Assert.Equal(BookArtifactSelector.AmbientChapterMatch.None, keys.AmbientMatch);
        Assert.True(keys.NeedsChapterClarification);

        // VACUITY GUARD: a real order of this book DOES resolve the same question.
        Assert.Equal(new[] { 3 }, WithAmbient("Does the conflict land in this chapter?", 3).ChapterOrders);
    }

    /// <summary>
    /// A BOOK WITH ONE CHAPTER NEVER ASKS WHICH CHAPTER: there is nothing to disambiguate. Enforced in the
    /// selector so it holds on the API and the client alike, rather than being hidden on one.
    /// </summary>
    [Theory]
    [InlineData(OwnersQuestion)]
    [InlineData("מה קורה בפרק?")]
    [InlineData("Does the conflict land in this chapter?")]
    public void AOneChapterBook_NeverAsksWhichChapter(string question)
    {
        var keys = BookArtifactSelector.Select(
            question, SingleChapterBook(), Register(), ambientChapterOrder: null);

        Assert.False(keys.NeedsChapterClarification);

        // VACUITY GUARD: the same question, the same absent ambient key, on a book with more than one
        // chapter DOES ask - so the silence above is the one-chapter rule and not a dead flag.
        Assert.True(WithoutAmbient(question).NeedsChapterClarification);
    }

    /// <summary>
    /// NAMING CHAPTER 5 WHILE CHAPTER 3 IS OPEN MUST ANSWER ABOUT 5. This is the failure that costs the
    /// most: a confident, cited answer about the wrong chapter of the author's own manuscript is
    /// fabrication with a citation attached.
    ///
    /// <para>It holds STRUCTURALLY, not by score: the ambient branch is unreachable once an explicit
    /// reference resolved, so the open chapter must be ABSENT from the selection, not merely ranked
    /// below.</para>
    /// </summary>
    [Theory]
    [InlineData("What happens in chapter 5?", 2)]
    [InlineData("מה קורה בפרק 5?", 2)]
    [InlineData("What does Salt and Rope establish?", 7)]
    public void AnExplicitReference_WinsOverTheOpenChapter(string question, int open)
    {
        var keys = WithAmbient(question, open);

        Assert.DoesNotContain(open, keys.ChapterOrders);
        Assert.DoesNotContain(open, keys.EscalationChapterOrders);
        Assert.Equal(BookArtifactSelector.AmbientChapterMatch.None, keys.AmbientMatch);
        Assert.Null(keys.AmbientChapterOrder);
        Assert.False(keys.NeedsChapterClarification);

        // VACUITY GUARD ONE: the explicit reference really did resolve, so the absence above is the
        // precedence rule and not a question that selected nothing at all.
        Assert.NotEmpty(keys.ChapterOrders);

        // VACUITY GUARD TWO: that same open chapter IS live on this call - a deictic question resolves
        // it - so the ambient key was supplied and ignored, not silently dropped by the harness.
        Assert.Equal(new[] { open }, WithAmbient("what happens in this chapter?", open).ChapterOrders);
    }

    /// <summary>
    /// AND AN EXPLICIT REFERENCE THAT FAILED TO RESOLVE STILL WINS. "Chapter 40" on an 8-chapter book
    /// names a chapter, so letting the open chapter answer in its place is the same wrong-chapter failure
    /// through a quieter door. It blocks the substitution AND asks.
    /// </summary>
    [Theory]
    [InlineData("What happens in chapter 40?")]
    [InlineData("מה קורה בפרק 40?")]
    public void AnExplicitNumberTheBookDoesNotHave_BlocksTheOpenChapter_AndAsks(string question)
    {
        var keys = WithAmbient(question, 3);

        Assert.Empty(keys.ChapterOrders);
        Assert.Empty(keys.EscalationChapterOrders);
        Assert.Equal(BookArtifactSelector.AmbientChapterMatch.None, keys.AmbientMatch);
        Assert.Equal(new[] { 40 }, keys.UnresolvedChapterNumbers);
        Assert.True(keys.NeedsChapterClarification);

        // VACUITY GUARD: the same shape with an IN-RANGE number resolves explicitly and never asks.
        var inRange = WithAmbient(question.Replace("40", "4"), 3);
        Assert.NotEmpty(inRange.ChapterOrders);
        Assert.False(inRange.NeedsChapterClarification);
    }

    /// <summary>
    /// The briefs stay the default and the budget is spent only where the question earns it. A question
    /// that names no location word never reaches any ambient tier (a deictic marker alone is not enough), so a
    /// chapter merely BEING open changes nothing about what is selected or spent.
    /// </summary>
    [Theory]
    [InlineData("Who is Miriam?")]
    [InlineData("What did the review say about pacing?")]
    [InlineData("מי זו מרים?")]
    [InlineData("How do I export my book?")]
    public void ALocationFreeQuestion_SelectsAndEscalatesNothing_EvenWithAChapterOpen(string question)
    {
        var open = WithAmbient(question, 3);
        var closed = WithoutAmbient(question);

        Assert.Empty(open.ChapterOrders);
        Assert.Empty(open.EscalationChapterOrders);
        Assert.Equal(BookArtifactSelector.AmbientChapterMatch.None, open.AmbientMatch);
        Assert.False(open.NeedsChapterClarification);

        // EVERY OTHER KEY but ChapterCount matches the call with nothing open, so no tier can leak into a question that
        // earned nothing. Field by field: a record's generated equality compares its lists by REFERENCE,
        // so == between two selections would be false and prove nothing.
        Assert.Equal(closed.ChapterOrders, open.ChapterOrders);
        Assert.Equal(closed.CharacterNames, open.CharacterNames);
        Assert.Equal(closed.Dimensions, open.Dimensions);
        Assert.Equal(closed.EscalationChapterOrders, open.EscalationChapterOrders);
        Assert.Equal(closed.AmbiguousChapterNumbers, open.AmbiguousChapterNumbers);
        Assert.Equal(closed.UnresolvedChapterNumbers, open.UnresolvedChapterNumbers);
        Assert.Equal(closed.HasLocationCue, open.HasLocationCue);
        Assert.Equal(closed.AmbientMatch, open.AmbientMatch);
        Assert.Equal(closed.AmbientChapterOrder, open.AmbientChapterOrder);
        Assert.Equal(closed.NeedsChapterClarification, open.NeedsChapterClarification);
    }

    /// <summary>
    /// THE CHARACTER-PLUS-POSITION ESCALATION IS UNTOUCHED BY THE OPEN CHAPTER: a character name paired
    /// with a positional cue escalates to that END of the book, with a chapter open or not. This is the
    /// bucket (f) shape, and a positional word never resolves to the ambient chapter.
    /// </summary>
    [Theory]
    [InlineData("Does Miriam appear in the first chapter?", 0)]
    [InlineData("How does Miriam's story end?", 7)]
    public void APositionalEscalation_IsUnchangedByTheOpenChapter(string question, int expected)
    {
        Assert.Equal(new[] { expected }, WithoutAmbient(question).EscalationChapterOrders);
        Assert.Equal(new[] { expected }, WithAmbient(question, 3).EscalationChapterOrders);
    }

    /// <summary>A bare positional question does not acquire the open chapter either: "how does it end"
    /// with order 3 open must not silently pull that chapter.</summary>
    [Fact]
    public void ABarePositionalQuestion_DoesNotPullTheOpenChapter()
    {
        var keys = WithAmbient("How does it end?", 3);

        Assert.Empty(keys.ChapterOrders);
        Assert.Empty(keys.EscalationChapterOrders);

        // VACUITY GUARD: the same open chapter resolves for a question that earns it.
        Assert.Equal(new[] { 3 }, WithAmbient("How does this chapter end?", 3).ChapterOrders);
    }

    /// <summary>
    /// TIER 2: a bare location word plus another book-content signal - a resolved character or a review
    /// dimension - is escalation-eligible, because the co-occurring signal is itself evidence that this is
    /// a question about the book's content.
    ///
    /// <para>A POSITIONAL WORD IS NOT ONE OF THOSE SIGNALS: as one, it would escalate the OPEN chapter for
    /// a question about the first or last one. "How does the chapter end?" is in the tier-3 row below,
    /// where it grounds without spending raw text.</para>
    /// </summary>
    [Theory]
    [InlineData("What does Miriam do in the chapter?")]
    [InlineData("Is the pacing of the chapter working?")]
    [InlineData("מה קורה עם הקצב בפרק?")]
    [InlineData("מה אליהו עושה בפרק?")]
    public void TheBareNounWithAnotherSignal_ResolvesAndEscalates(string question)
    {
        var keys = WithAmbient(question, 3);

        Assert.Equal(new[] { 3 }, keys.ChapterOrders);
        Assert.Equal(new[] { 3 }, keys.EscalationChapterOrders);
        Assert.Equal(BookArtifactSelector.AmbientChapterMatch.BareNounWithSignal, keys.AmbientMatch);
        Assert.False(keys.NeedsChapterClarification);
    }

    /// <summary>
    /// TIER 3: the bare location word ALONE grounds but does not spend. It stays in the selection, so a
    /// bare "what happens in the chapter" prefers the open chapter's brief over the book-order fallback
    /// the ranker otherwise uses, while the raw-text budget is NOT committed to the most generic and most
    /// product-question-prone phrasing. The split-a-chapter rows are PRODUCT questions that use the
    /// singular word "chapter" while a chapter is open: tier 3 bounds their cost to a ranking preference.
    /// </summary>
    [Theory]
    [InlineData("What happens in the chapter?")]
    [InlineData("מה קורה בפרק?")]
    [InlineData("How do I split a chapter?")]
    [InlineData("איך מפצלים פרק?")]
    // A POSITION INSIDE THE CHAPTER IS NOT A CHAPTER ORDINAL: "the end OF the chapter" is about the open
    // chapter, "the LAST chapter" about another one. Only the ordinal blocks the ambient key, so these
    // two rows still ground, at tier 3 without raw text.
    [InlineData("How does the chapter end?")]
    [InlineData("מה קורה בסוף הפרק?")]
    public void TheBareNounAlone_Grounds_ButDoesNotSpendTheRawTextBudget(string question)
    {
        var keys = WithAmbient(question, 3);

        Assert.Equal(new[] { 3 }, keys.ChapterOrders);
        Assert.Equal(BookArtifactSelector.AmbientChapterMatch.BareNounAlone, keys.AmbientMatch);
        Assert.False(keys.NeedsChapterClarification);

        // THE SPEND IS THE POINT OF THE TIER: no raw text.
        Assert.Empty(keys.EscalationChapterOrders);

        // VACUITY GUARD: the same open chapter, the same book, a question carrying a marker word DOES
        // escalate - so the empty set above is the tier rule and not an ambient key that never escalates.
        Assert.Equal(new[] { 3 }, WithAmbient("what happens in this chapter?", 3).EscalationChapterOrders);
    }

    /// <summary>
    /// THE PLURAL IS EXCLUDED FROM EVERY AMBIENT RULE. "כמה פרקים יש בספר" is a question about the whole
    /// book, so narrowing it to the one chapter that happens to be open would answer a different question
    /// AND spend an escalation on it. English needs no twin: "chapters" is not in the location vocabulary
    /// and the whole-word check already refuses to match "chapter" inside it.
    /// </summary>
    [Theory]
    [InlineData("כמה פרקים יש בספר?")]
    [InlineData("How many chapters are in my book?")]
    public void ThePluralLocationWord_NeverResolvesTheOpenChapter(string question)
    {
        var keys = WithAmbient(question, 3);

        Assert.Empty(keys.ChapterOrders);
        Assert.Empty(keys.EscalationChapterOrders);
        Assert.Equal(BookArtifactSelector.AmbientChapterMatch.None, keys.AmbientMatch);

        // AND IT DOES NOT ASK EITHER: a book-wide question is not a question whose chapter is unclear.
        Assert.False(keys.NeedsChapterClarification);

        // VACUITY GUARD: the SINGULAR of the same word, same book, same open chapter, does resolve.
        Assert.Equal(new[] { 3 }, WithAmbient("מה קורה בפרק?", 3).ChapterOrders);
    }

    /// <summary>
    /// A chapter named by position WHILE ANOTHER CHAPTER IS OPEN. Naming a chapter by position is naming a
    /// chapter, so the ordinal blocks the ambient substitution on the same terms as an out-of-range
    /// explicit number, and the clarifying question, which can find the right chapter, is free to fire.
    /// Without the block, "מה קורה בפרק האחרון?" with order 3 open reaches tier 3, grounds the open chapter
    /// and suppresses the clarifying question.
    /// </summary>
    [Theory]
    [InlineData("מה קורה בפרק האחרון?", 3)]
    [InlineData("What happens in the first chapter?", 4)]
    [InlineData("What happens in the last chapter?", 3)]
    [InlineData("מה קורה בפרק הראשון?", 5)]
    [InlineData("איך נגמר הפרק האחרון?", 0)]
    public void AChapterNamedByPosition_BlocksTheOpenChapter_AndAsks(string question, int open)
    {
        var keys = WithAmbient(question, open);

        Assert.Empty(keys.ChapterOrders);
        Assert.Empty(keys.EscalationChapterOrders);
        Assert.Equal(BookArtifactSelector.AmbientChapterMatch.None, keys.AmbientMatch);
        Assert.Null(keys.AmbientChapterOrder);
        Assert.True(keys.NeedsChapterClarification);

        // VACUITY GUARD: that open chapter is live on this call - a deictic question resolves it - so the
        // empty selection above is the positional rule and not an ambient key the harness never supplied.
        Assert.Equal(new[] { open }, WithAmbient("what happens in this chapter?", open).ChapterOrders);
    }

    /// <summary>
    /// AND THE OPEN CHAPTER CHANGES NOTHING ABOUT SUCH A QUESTION - every key but ChapterCount, not just the
    /// ones asserted above: a positional word never resolves to the ambient chapter. Compared field by field
    /// because the record's lists compare by reference.
    /// </summary>
    [Theory]
    [InlineData("מה קורה בפרק האחרון?")]
    [InlineData("What happens in the first chapter?")]
    public void AChapterNamedByPosition_SelectsIdentically_OpenOrNot(string question)
    {
        var open = WithAmbient(question, 3);
        var closed = WithoutAmbient(question);

        Assert.Equal(closed.ChapterOrders, open.ChapterOrders);
        Assert.Equal(closed.CharacterNames, open.CharacterNames);
        Assert.Equal(closed.Dimensions, open.Dimensions);
        Assert.Equal(closed.EscalationChapterOrders, open.EscalationChapterOrders);
        Assert.Equal(closed.AmbiguousChapterNumbers, open.AmbiguousChapterNumbers);
        Assert.Equal(closed.UnresolvedChapterNumbers, open.UnresolvedChapterNumbers);
        Assert.Equal(closed.HasLocationCue, open.HasLocationCue);
        Assert.Equal(closed.AmbientMatch, open.AmbientMatch);
        Assert.Equal(closed.AmbientChapterOrder, open.AmbientChapterOrder);
        Assert.Equal(closed.NeedsChapterClarification, open.NeedsChapterClarification);

        // VACUITY GUARD: the clarify flag really is TRUE for this question, so the equality above is two
        // matching real answers and not two matching defaults.
        Assert.True(open.NeedsChapterClarification);
    }

    /// <summary>
    /// A DEICTIC MARKER STILL OUTRANKS A CHAPTER ORDINAL, because tier 1 is checked before the block. "Is
    /// this the last chapter?" carries both, and the marker is the word that says which chapter is meant:
    /// the one on screen. Without it, any deictic question that contains "last" would lose tier 1.
    /// </summary>
    [Theory]
    [InlineData("Is this the last chapter?")]
    [InlineData("האם זה הפרק האחרון?")]
    [InlineData("האם הפרק הזה הוא הראשון?")]
    public void ADeicticMarker_OutranksAChapterOrdinal(string question)
    {
        var keys = WithAmbient(question, 3);

        Assert.Equal(new[] { 3 }, keys.ChapterOrders);
        Assert.Equal(new[] { 3 }, keys.EscalationChapterOrders);
        Assert.Equal(BookArtifactSelector.AmbientChapterMatch.Deictic, keys.AmbientMatch);
        Assert.False(keys.NeedsChapterClarification);
    }

    /// <summary>
    /// THE POSITIONAL PAIR IS UNTOUCHED BY THE ORDINAL BLOCK, asserted on the ESCALATION SET because that
    /// set is the bucket (f) signature. A character name plus a position still resolves to that END of the
    /// book, with a chapter open or not, and the position is read from the FULL positional vocabulary:
    /// chapter ordinals ("first") and within-chapter words ("end") alike.
    /// </summary>
    [Theory]
    [InlineData("Does Miriam appear in the first chapter?", 0)]
    [InlineData("How does Miriam's story end?", 7)]
    [InlineData("Does Miriam appear in the last chapter?", 7)]
    public void ThePositionalPair_IsUnchangedByTheBlock(string question, int expected)
    {
        Assert.Equal(new[] { expected }, WithoutAmbient(question).EscalationChapterOrders);
        Assert.Equal(new[] { expected }, WithAmbient(question, 3).EscalationChapterOrders);
        Assert.Equal(BookArtifactSelector.AmbientChapterMatch.None, WithAmbient(question, 3).AmbientMatch);
    }

    /// <summary>
    /// The clarify predicate against a NON-EMPTY escalation set. The positional pair is the one selection
    /// that carries a chapter's raw text without that chapter entering <c>ChapterOrders</c>, so a "nothing
    /// resolved" test alone would put "which chapter did you mean?" chips under an answer built from that
    /// chapter's prose. A question answered from a chapter's own prose is not a question that needs asking.
    /// </summary>
    [Theory]
    [InlineData("Does Miriam appear in the first chapter?", 0)]
    [InlineData("How does Miriam's story end?", 7)]
    public void AQuestionWhoseRawTextWasCarried_NeverAsksWhichChapter(string question, int escalated)
    {
        var keys = WithAmbient(question, 5);

        // The state itself: nothing RESOLVED, and yet a chapter's prose is on its way into the prompt.
        Assert.Empty(keys.ChapterOrders);
        Assert.Equal(new[] { escalated }, keys.EscalationChapterOrders);

        Assert.False(keys.NeedsChapterClarification);
        Assert.False(WithoutAmbient(question).NeedsChapterClarification);

        // VACUITY GUARD: the same shape MINUS the register-resolved name escalates NOTHING and DOES ask -
        // so the silence above is the escalation set and not a question shape that can never ask.
        var withoutTheName = WithAmbient("Does anyone appear in the first chapter?", 5);
        Assert.Empty(withoutTheName.EscalationChapterOrders);
        Assert.True(withoutTheName.NeedsChapterClarification);
    }

    /// <summary>
    /// Three gate selections pinned as literals, so a change that moves one fails here and not only on a
    /// GPU gate. gp1 is the bucket (f) signature: a character name plus a position, resolved through the
    /// positional pair. gf6 and gf7 carry a chapter number, which resolves to the one chapter a title
    /// names, or else to the author's 1-based count (order N-1); the expected values are that rule, not
    /// whatever the code happens to do. The book shapes are the gate's own: book A (<c>צל הירח</c>) has 8
    /// chapters and book C (<c>Draft Zero</c>) has 4.
    /// </summary>
    [Fact]
    public void TheBucketFAndPositionalPairSignatures_AreExactlyWhatThreeGatesMeasured()
    {
        var bookA = Chapters();                                    // 8 chapters, orders 0-7
        var bookC = Chapters().Take(4).ToList();                   // 4 chapters, orders 0-3
        var register = HebrewRegister();

        // gf6: no title in book C names chapter 3, so the author is COUNTING from 1 and their third
        // chapter is order 2.
        var gf6 = BookArtifactSelector.Select(
            "What happens in chapter 3 of my book?", bookC, register, ambientChapterOrder: 0);
        Assert.Equal(new[] { 2 }, gf6.ChapterOrders);
        Assert.Equal(new[] { 2 }, gf6.EscalationChapterOrders);
        Assert.Equal(BookArtifactSelector.AmbientChapterMatch.None, gf6.AmbientMatch);
        Assert.False(gf6.NeedsChapterClarification);

        // gf7: book A's order 4 is TITLED "Chapter 5", so the title decides and the whole escalation goes
        // to that one chapter.
        var gf7 = BookArtifactSelector.Select(
            "מה קורה בפרק 5?", bookA, register, ambientChapterOrder: 0);
        Assert.Equal(new[] { 4 }, gf7.ChapterOrders);
        Assert.Equal(new[] { 4 }, gf7.EscalationChapterOrders);
        Assert.Equal(BookArtifactSelector.AmbientChapterMatch.None, gf7.AmbientMatch);
        Assert.False(gf7.NeedsChapterClarification);

        // gp1: nothing selected and order 0 escalated; the answer is built from that chapter's own prose,
        // so the clarify flag stays false.
        var gp1 = BookArtifactSelector.Select(
            "האם מירב מופיעה בפרק הראשון?", bookA, register, ambientChapterOrder: 5);
        Assert.Empty(gp1.ChapterOrders);
        Assert.Equal(new[] { 0 }, gp1.EscalationChapterOrders);
        Assert.Equal(BookArtifactSelector.AmbientChapterMatch.None, gp1.AmbientMatch);
        Assert.Null(gp1.AmbientChapterOrder);
        Assert.False(gp1.NeedsChapterClarification);

        // VACUITY GUARD: the Hebrew register really did resolve the name, so gp1's escalation is the
        // positional PAIR and not a bare positional word that happened to land on chapter 0.
        Assert.Equal(new[] { "מירב" }, gp1.CharacterNames);
    }

    /// <summary>
    /// A grounded chapter never produces a clarifying question, swept over a corpus of chapter-shaped
    /// questions because the rule is a property of the feature, not of single rows. Show asking "which
    /// chapter?" while the chapter is open on screen is a failure, not a safe default. It holds because
    /// the flag's condition opens with "no chapter resolved", and the selection is populated by an
    /// explicit reference or the ambient key.
    /// </summary>
    [Fact]
    public void NoQuestionThatResolvedAChapter_EverAsksWhichChapter()
    {
        var questions = new[]
        {
            OwnersQuestion, "בפרק הזה יש מספיק מתח?", "הפרק שאני עורך מרגיש איטי",
            "Does the conflict land in this chapter?", "Is the current chapter too slow?",
            "What happens in the chapter?", "מה קורה בפרק?", "How do I split a chapter?",
            "What does Miriam do in the chapter?", "What happens in chapter 5?", "מה קורה בפרק 5?",
            "What does Salt and Rope establish?", "Who is Miriam?", "How does it end?",
            // The two shapes that carry a chapter's raw text WITHOUT resolving one.
            "Does Miriam appear in the first chapter?", "How does Miriam's story end?",
            // ...and the positional shapes that resolve nothing at all.
            "מה קורה בפרק האחרון?", "What happens in the first chapter?"
        };

        Assert.NotEmpty(questions);   // VACUITY GUARD: the sweep has something to sweep

        // GROUNDED AT ALL, not merely RESOLVED: a chapter's raw text riding into the prompt grounds the
        // answer just as a resolved chapter does.
        var offenders = questions
            .Select(q => (Question: q, Keys: WithAmbient(q, 3)))
            .Where(x => x.Keys.NeedsChapterClarification
                        && (x.Keys.ChapterOrders.Count > 0 || x.Keys.EscalationChapterOrders.Count > 0))
            .Select(x => x.Question)
            .ToList();

        Assert.Empty(offenders);

        // VACUITY GUARD: this corpus really does resolve chapters AND really does escalate without
        // resolving (so neither half of the filter above was empty for want of an instance) AND the flag
        // really can be true for some question in it (so the sweep is not measuring a constant false).
        Assert.Contains(questions, q => WithAmbient(q, 3).ChapterOrders.Count > 0);
        Assert.Contains(
            questions,
            q => WithAmbient(q, 3).ChapterOrders.Count == 0
                 && WithAmbient(q, 3).EscalationChapterOrders.Count > 0);
        Assert.Contains(questions, q => WithoutAmbient(q).NeedsChapterClarification);
        Assert.Contains(questions, q => WithAmbient(q, 3).NeedsChapterClarification);
    }

    /// <summary>
    /// The clarify predicate on its own inputs, stated as representative truth-table rows so the rule has
    /// one definition a reader can check without reconstructing it from question fixtures. The escalated
    /// count can only make the answer FALSE: the predicate asks only where nothing was carried.
    /// </summary>
    [Theory]
    // resolved, escalated, locationWord, unresolvedNumbers, chapterCount => asks?
    [InlineData(1, 0, true, 0, 8, false)]     // a chapter resolved: never asks, whatever else is true
    [InlineData(1, 0, true, 1, 8, false)]
    [InlineData(0, 0, true, 0, 8, true)]      // chapter-shaped by a location word, nothing carried
    [InlineData(0, 0, false, 1, 8, true)]     // chapter-shaped by an out-of-range number
    [InlineData(0, 0, false, 0, 8, false)]    // not chapter-shaped at all
    [InlineData(0, 0, true, 1, 1, false)]     // a one-chapter book has nothing to disambiguate
    [InlineData(0, 1, true, 0, 8, false)]     // raw text was carried, so the chapter is not unknown
    [InlineData(0, 1, false, 1, 8, false)]    // ...including when the question also named a missing number
    [InlineData(1, 1, true, 0, 8, false)]     // both halves grounded: still silent
    public void TheClarifyPredicate_IsExactlyThis(
        int resolved, int escalated, bool locationWord, int unresolved, int chapters, bool expected)
        => Assert.Equal(
            expected,
            BookArtifactSelector.NeedsClarification(resolved, escalated, locationWord, unresolved, chapters));
}
