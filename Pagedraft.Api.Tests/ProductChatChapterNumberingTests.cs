using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Pagedraft.Api.Models;
using Pagedraft.Api.Services.Chat;
using Xunit;

namespace Pagedraft.Api.Tests;

/// <summary>
/// The chapter-numbering seam. Chapter orders are 0-based on the wire (refs, labels, brief headings)
/// and 1-based wherever the author reads (the client's <c>chapterDisplayNumber</c>). The invariant: no
/// surface the author can read shows two different numbers for one chapter. The half decidable
/// without a model is pinned here:
/// <list type="number">
///   <item>inside one composed prompt, one chapter has exactly ONE number AS DATA, the wire's;</item>
///   <item>every chapter-scoped block carries the FINISHED author-facing name, its number pre-computed
///     by <c>BookArtifactBlocks.AuthorFacingChapterName</c>, because the model cannot apply the offset;</item>
///   <item>the grounding clause points at that line and does not teach the offset as a worked case;</item>
///   <item>the wire ref for order 0 is <c>chapter-text:0</c>, and the author's number for it is 1, one
///     half of a cross-stack pair (<see cref="TheWireRefAndTheAuthorsNumber_AgreeAcrossTheStack"/>).</item>
/// </list>
/// Whether the model COPIES the line is a gate measurement. Pure: no model, GPU, network or database.
/// </summary>
public class ProductChatChapterNumberingTests
{
    /// <summary>The chapter the AUTHOR calls chapter 1 is the chapter at wire order 0. The client spec
    /// named by the cross-stack test below states the same literal; it is the whole content of the
    /// contract, so it is stated rather than derived on either side.</summary>
    private const int WireOrderOfTheAuthorsFirstChapter = 0;

    private const int AuthorsNumberForWireOrderZero = 1;

    private static GuideDocument Guide()
        => new("export", "stage", "author", "2026-01-01", "en", "50-export.en.md", 50,
               new[] { "# Export" }, "Body of export.");

    private static BookArtifactBlock EscalatedWholeChapter(string language, int order, string title)
        => BookArtifactBlocks.ChapterText(
            language, order, title,
            new BookChatExcerpts.Excerpt("The harbour was dark.", IsWholeChapter: true, EstimatedTokens: 6),
            rank: 100 - order)!;

    // The author-facing name's frame, one per answer language, written out rather than taken from
    // AuthorFacingChapterName: a derived expectation would survive the renderer emitting the wrong
    // language, and the model copies this line into its answer.

    private const string EnFrame = "the author calls this chapter: ";
    private const string HeFrame = "המחבר קורא לפרק הזה: ";

    /// <summary>The frame the answer's language must carry.</summary>
    private static string Frame(string language) => language == "he" ? HeFrame : EnFrame;

    /// <summary>The author's number as it is written INSIDE the line, in the answer's language.</summary>
    private static string AuthorsNumberWord(string language, int authorsNumber)
        => language == "he" ? $"פרק {authorsNumber}" : $"chapter {authorsNumber}";

    /// <summary>The whole expected line for a titled chapter.</summary>
    private static string ExpectedNameLine(string language, int authorsNumber, string title)
        => $"{Frame(language)}{title} ({AuthorsNumberWord(language, authorsNumber)})";

    /// <summary>
    /// Every chapter number the BOOK section prints AS DATA, matched by the three data renderers'
    /// patterns (bracketed label, chapter-keyed ref, brief heading).
    ///
    /// <para>Scoped to the BOOK section because the rule strings above it print numbers that name no
    /// chapter (the citation clause's example "chapter-text:7"). The author-facing name line carries
    /// <c>order + 1</c> on purpose and matches none of the patterns: it is not data but the finished
    /// fragment the model copies, covered by
    /// <see cref="EveryChapterScopedBlock_CarriesTheAuthorFacingName_WithTheNumberAlreadyComputed"/>.</para>
    /// </summary>
    private static IReadOnlyList<int> ChapterNumbersPrintedInTheBookSection(string prompt)
    {
        var start = prompt.IndexOf(ProductChatPrompt.BookMarker, StringComparison.Ordinal);
        var section = start < 0 ? string.Empty : prompt[start..];

        var found = new List<int>();

        // The bracketed labels: [CHAPTER 0, whole chapter] / [CHAPTER 0 EXCERPT, ...].
        foreach (Match m in Regex.Matches(section, @"\[CHAPTER (\d+)[ ,]"))
            found.Add(int.Parse(m.Groups[1].Value));

        // The three chapter-keyed refs, in the block headers that license them.
        foreach (Match m in Regex.Matches(section, @"chapter-(?:brief|summary|text):(\d+)"))
            found.Add(int.Parse(m.Groups[1].Value));

        // The shared brief heading, which the whole-book review also parses.
        foreach (Match m in Regex.Matches(section, @"## Chapter (\d+):"))
            found.Add(int.Parse(m.Groups[1].Value));

        return found;
    }

    /// <summary>
    /// A book-scoped prompt for an ESCALATED chapter at order 0 prints the number 0 for that chapter as
    /// data and never the number 1: rendering "[CHAPTER 1, whole chapter]" above "ref=chapter-text:0"
    /// would put two numbers for one chapter inside the model's own input.
    /// </summary>
    [Theory]
    [InlineData("en")]
    [InlineData("he")]
    public void AnEscalatedChapterAtOrderZero_IsPrintedWithExactlyOneNumber_AndItIsTheWiresZero(string language)
    {
        var blocks = new[]
        {
            EscalatedWholeChapter(language, WireOrderOfTheAuthorsFirstChapter, "The Dark Harbour")
        };

        var prompt = ProductChatPrompt.ComposeInstruction(
            language, new[] { Guide() }, Array.Empty<ProductChatTurn>(), blocks, "Shadow of the Moon");

        var printed = ChapterNumbersPrintedInTheBookSection(prompt);

        // VACUITY GUARD: the derivation really found the chapter this composition carries. Without it a
        // regex that stopped matching would green this test by finding nothing at all.
        Assert.NotEmpty(printed);

        Assert.All(printed, n => Assert.Equal(WireOrderOfTheAuthorsFirstChapter, n));
        Assert.DoesNotContain(AuthorsNumberForWireOrderZero, printed);
    }

    /// <summary>
    /// The same property through the real budget loop rather than the composer: the numbering must hold
    /// on the string a provider is actually handed, since composing and delivering can differ.
    /// </summary>
    [Theory]
    [InlineData("en")]
    [InlineData("he")]
    public void ThroughTheRealBudgetLoop_TheEscalatedChaptersNumber_IsStillOnlyTheWires(string language)
    {
        var blocks = new[]
        {
            BookArtifactBlocks.Statuses(null, null, null),
            EscalatedWholeChapter(language, WireOrderOfTheAuthorsFirstChapter, "The Dark Harbour")
        };

        var composed = ProductChatBudget.Compose(
            language, new[] { Guide() }, Array.Empty<ProductChatTurn>(),
            question: "What happens in this chapter?", budgetTokens: 14080, bookBlocks: blocks,
            bookTitle: "Shadow of the Moon");

        var printed = ChapterNumbersPrintedInTheBookSection(composed.Instruction);

        Assert.NotEmpty(printed);
        Assert.All(printed, n => Assert.Equal(WireOrderOfTheAuthorsFirstChapter, n));

        // And the clause that POINTS AT the author-facing line reaches what the provider is handed, in
        // the system slot AND in the user message (Ollama truncates from the START).
        var pointer = language == "he"
            ? "בבלוק של כל פרק יש שורה עם השם שהמחבר משתמש בו"
            : "Each chapter's block carries a line with the name the author has for it";
        Assert.Contains(pointer, composed.SystemMessage, StringComparison.Ordinal);
        Assert.Contains(pointer, composed.Instruction, StringComparison.Ordinal);

        // And the line it points at is in the composed BOOK section, in the language this composition is
        // answered in. The expectation is a LITERAL: deriving it from AuthorFacingChapterName would
        // survive both a broken conversion and a frame emitted in the wrong language.
        Assert.Contains(
            ExpectedNameLine(language, AuthorsNumberForWireOrderZero, "The Dark Harbour"),
            composed.Instruction, StringComparison.Ordinal);
    }

    /// <summary>
    /// The book-aware grounding string tells the model that the numbers in the labels and refs are
    /// internal, and that the author's name for a chapter is on a line it can COPY. It asks for no
    /// arithmetic: the model fails the offset above order 0.
    ///
    /// <para>Asserted as one span with the clause that owns the bracketed labels, so it goes red if the
    /// sentence is lifted out into a free-standing rule (prohibition stacking; see
    /// <c>docs/PRODUCT_CHAT_PROMPT_ATTEMPTS.md</c>).</para>
    /// </summary>
    [Fact]
    public void TheBookAwareGrounding_PointsAtTheAuthorFacingLine_InEnglish()
    {
        var message = ProductChatPrompt.SystemMessage("en", bookAware: true);

        Assert.Contains(
            "Those bracketed labels are for you and the author never sees them, so only your own " +
            "sentence carries that difference to them. The refs are internal too and the author never " +
            "sees them either, and so are their numbers. Each chapter's block carries a line with the " +
            "name the author has for it; name a chapter by copying that line.",
            message, StringComparison.Ordinal);

        // VACUITY GUARD: the BOOK-LESS message never retrieves a chapter, so the sentence there would mean
        // it had drifted out of the book-aware middle into the shared head.
        Assert.DoesNotContain(
            "the name the author has for it", ProductChatPrompt.SystemMessage("en", bookAware: false),
            StringComparison.Ordinal);
    }

    /// <summary>The Hebrew twin. It pins the sentence's PRESENCE, never its quality, which needs a native
    /// speaker.</summary>
    [Fact]
    public void TheBookAwareGrounding_PointsAtTheAuthorFacingLine_InHebrew()
    {
        var message = ProductChatPrompt.SystemMessage("he", bookAware: true);

        Assert.Contains(
            "גם המזהים פנימיים והמחבר אינו רואה גם אותם, וגם לא את המספרים שבהם. בבלוק של כל פרק יש " +
            "שורה עם השם שהמחבר משתמש בו; ציין פרק בהעתקת השורה הזו.",
            message, StringComparison.Ordinal);

        Assert.DoesNotContain(
            "בבלוק של כל פרק יש שורה", ProductChatPrompt.SystemMessage("he", bookAware: false),
            StringComparison.Ordinal);
    }

    /// <summary>
    /// The grounding clause does not teach the 0-vs-1 offset AS A WORKED CASE. Taught one instance, the
    /// model reproduces it as a lookup instead of applying <c>+1</c>, so the offset lives in a renderer
    /// where it is applied rather than taught. Nor does a literal <c>[CHAPTER</c> appear in either
    /// grounding string: a quoted label reaches the author's prose, and the prompt says nothing about the
    /// token at all, which is the point.
    ///
    /// <para>Three properties over BOTH grounding strings rather than an exact-text pin, so it stays
    /// true across a rewording.</para>
    /// </summary>
    [Theory]
    [InlineData("en")]
    [InlineData("he")]
    public void TheBookAwareGrounding_NoLongerTeachesTheOffsetAsAWorkedCase(string language)
    {
        var message = ProductChatPrompt.SystemMessage(language, bookAware: true);

        // VACUITY GUARD: this really is the book-aware clause and not an empty string, so the three
        // absences below are absences FROM something.
        var anchor = language == "he" ? "התוויות בסוגריים" : "Those bracketed labels are for you";
        Assert.Contains(anchor, message, StringComparison.Ordinal);

        // (1) NO LITERAL BRACKETED LABEL. The exemplar the model copies into prose.
        Assert.DoesNotContain("[CHAPTER", message, StringComparison.OrdinalIgnoreCase);

        // (2) NO WORKED CASE: the only concrete pair this clause could state is the offset one. The citation
        //     clause's example ("chapter-text:7") is a REF and survives, so the pattern is anchored on the
        //     word 'chapter' plus a bare number, not on digits generally.
        var workedCase = language == "he" ? @"פרק\s+\d" : @"\bchapter\s+\d";
        Assert.False(
            Regex.IsMatch(message, workedCase, RegexOptions.IgnoreCase),
            $"the {language} book-aware grounding names a specific chapter number: " +
            $"'{Regex.Match(message, workedCase, RegexOptions.IgnoreCase).Value}'. g4 measured the model " +
            "reproducing the clause's single worked example (order 0) and failing every order above it " +
            "(0 of 9); the author's number is pre-computed by AuthorFacingChapterName and must not be " +
            "taught as an operation or as an instance here.");

        // (3) NO ARITHMETIC ASKED FOR. The two counting bases stated together IS the operation, with or
        //     without an example attached.
        var countsFrom = language == "he" ? "סופרים פרקים מ-0" : "counts chapters from 0";
        Assert.DoesNotContain(countsFrom, message, StringComparison.Ordinal);
    }

    // The prompt property ("one chapter, one number as data") is order-independent, so it is pinned at
    // one order. The rendering property below is not: order 12 must say "chapter 13", so an
    // implementation that hard-coded the order-0 example passes at 0 and fails at 12. Hence many orders.

    /// <summary>
    /// Where the server adds the one; <see cref="TheWireRefAndTheAuthorsNumber_AgreeAcrossTheStack"/>
    /// checks it against where the CLIENT adds it.
    /// </summary>
    [Theory]
    [InlineData(0, 1)]
    [InlineData(3, 4)]
    [InlineData(5, 6)]
    [InlineData(7, 8)]
    [InlineData(12, 13)]
    [InlineData(27, 28)]
    public void TheAuthorsNumber_IsTheWireOrderPlusOne(int order, int authorsNumber)
        => Assert.Equal(authorsNumber, BookArtifactBlocks.AuthorsChapterNumber(order));

    /// <summary>
    /// Each chapter-scoped block producer renders the author-facing name with the number already
    /// computed: the escalated raw text, the structured brief and the author's own summary, one per
    /// chapter-keyed ref vocabulary (<c>chapter-text</c>, <c>chapter-brief</c>, <c>chapter-summary</c>).
    ///
    /// <para>It asserts the WHOLE rendered line, not just the number: the model's cheapest correct action
    /// has to be copying a finished string. Rows span orders AND answer languages, because a hard-coded
    /// worked example fails at order 12 and a hard-coded English frame fails every Hebrew row.</para>
    /// </summary>
    [Theory]
    [InlineData("en", 0, 1)]
    [InlineData("en", 3, 4)]
    [InlineData("en", 5, 6)]
    [InlineData("en", 7, 8)]
    [InlineData("en", 12, 13)]
    [InlineData("he", 0, 1)]
    [InlineData("he", 3, 4)]
    [InlineData("he", 5, 6)]
    [InlineData("he", 7, 8)]
    [InlineData("he", 12, 13)]
    public void EveryChapterScopedBlock_CarriesTheAuthorFacingName_WithTheNumberAlreadyComputed(
        string language, int order, int authorsNumber)
    {
        const string title = "The Dark Harbour";
        var expected = ExpectedNameLine(language, authorsNumber, title);

        var blocks = ChapterScopedBlocks(language, order, title);

        // VACUITY GUARD: all three producers really returned a block. Two of them are nullable and would
        // otherwise green this by contributing nothing.
        Assert.Equal(3, blocks.Count);

        foreach (var (name, block) in blocks)
        {
            Assert.True(
                block.Text.Contains(expected, StringComparison.Ordinal),
                $"the {name} block composed for a {language} answer at wire order {order} does not carry " +
                $"the author-facing name line '{expected}'; the author calls this chapter {authorsNumber}, " +
                $"g4 measured the model unable to derive that from the wire order itself (0 of 9 correct " +
                $"above order 0), and g5 measured it COPYING the line - so the line has to already be in " +
                $"the language the answer is written in. Block text was:\n{block.Text}");

            // And the line stands ALONE, so copying it cannot drag the chapter's body along.
            Assert.Contains("\n" + expected + "\n", "\n" + block.Text + "\n", StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// A Hebrew-composed chapter-scoped block carries NO Latin-script <c>chapter</c> frame on its
    /// author-facing name line. The model copies that line into its answer, so an English frame there is
    /// an English fragment in Hebrew prose, dragging its punctuation to the wrong end of an RTL sentence.
    ///
    /// <para>Scoped to the name line, not the block: the label <c>[CHAPTER 7, whole chapter]</c> and the
    /// ref <c>chapter-text:7</c> stay English, as a safety label and a wire key, and the grounding clause
    /// quotes 'whole chapter' verbatim in both languages.</para>
    /// </summary>
    [Theory]
    [InlineData(0, 1)]
    [InlineData(7, 8)]
    [InlineData(38, 39)]
    public void NoHebrewComposedBlock_CarriesTheLatinChapterFrame_OnItsAuthorFacingNameLine(
        int order, int authorsNumber)
    {
        const string title = "השביל הנסתר";
        var blocks = ChapterScopedBlocks("he", order, title);

        Assert.Equal(3, blocks.Count);

        foreach (var (name, block) in blocks)
        {
            var nameLine = block.Text
                .Split('\n')
                .SingleOrDefault(l => l.Contains(HeFrame, StringComparison.Ordinal));

            // VACUITY GUARD: there really is a Hebrew name line to inspect, so the absences below are
            // absences FROM something rather than from a line that stopped being rendered.
            Assert.True(nameLine != null,
                $"the {name} block composed for a Hebrew answer carries no author-facing name line at all " +
                $"(looked for '{HeFrame}'). Block text was:\n{block.Text}");

            Assert.False(
                nameLine!.Contains("chapter", StringComparison.OrdinalIgnoreCase),
                $"the {name} block's author-facing name line, composed for a HEBREW answer, still carries " +
                $"the Latin-script 'chapter' frame: '{nameLine}'. g5 measured the model copying this line " +
                $"verbatim, so an English frame here is an English fragment inside the author's Hebrew " +
                $"prose (7 of 45 runs), dragging its punctuation to the wrong end of an RTL sentence.");

            // And what it says instead is the author's number, in Hebrew, on that same line.
            Assert.Contains(
                AuthorsNumberWord("he", authorsNumber), nameLine, StringComparison.Ordinal);
        }
    }

    /// <summary>The three chapter-scoped producers, one order, one answer language, named so a failure
    /// says which one broke.</summary>
    private static IReadOnlyList<(string Name, BookArtifactBlock Block)> ChapterScopedBlocks(
        string language, int order, string? title)
        => new (string, BookArtifactBlock)[]
        {
            ("chapter-text", BookArtifactBlocks.ChapterText(
                language, order, title,
                new BookChatExcerpts.Excerpt("The harbour was dark.", IsWholeChapter: true, EstimatedTokens: 6),
                rank: 1)!),
            ("chapter-brief", BookArtifactBlocks.ChapterBrief(
                language,
                new ChapterBrief { Order = order, Title = title ?? string.Empty, Summary = "They reach the harbour." },
                authorSummary: null, rank: 1)),
            ("chapter-summary", BookArtifactBlocks.AuthorSummary(
                language, order, title, "What I meant to do in this chapter.", rank: 1)!)
        };

    /// <summary>
    /// An UNTITLED chapter renders the author's number alone; a PROSE title renders both ("Low Tide
    /// (chapter 7)"); a title that IS A NUMBER (<c>פרק 28</c> at wire order 0) renders alone, because the
    /// title resolves the author's question (<c>BookArtifactSelector.TitleNamesAnyChapterNumber</c>) and
    /// "(פרק 1)" would contradict it in the string the model copies. Both languages are pinned: on an
    /// untitled chapter the frame plus the number is the ENTIRE line.
    /// </summary>
    [Theory]
    [InlineData("en", null, 0, "the author calls this chapter: chapter 1")]
    [InlineData("en", "", 12, "the author calls this chapter: chapter 13")]
    [InlineData("en", "   ", 3, "the author calls this chapter: chapter 4")]
    [InlineData("en", "פרק 28", 0, "the author calls this chapter: פרק 28")]
    [InlineData("en", "Chapter 16", 6, "the author calls this chapter: Chapter 16")]
    [InlineData("en", "Low Tide", 6, "the author calls this chapter: Low Tide (chapter 7)")]
    [InlineData("he", null, 0, "המחבר קורא לפרק הזה: פרק 1")]
    [InlineData("he", "", 12, "המחבר קורא לפרק הזה: פרק 13")]
    [InlineData("he", "   ", 3, "המחבר קורא לפרק הזה: פרק 4")]
    [InlineData("he", "פרק 28", 0, "המחבר קורא לפרק הזה: פרק 28")]
    [InlineData("he", "Chapter 16", 6, "המחבר קורא לפרק הזה: Chapter 16")]
    [InlineData("he", "המנעול השבור", 6, "המחבר קורא לפרק הזה: המנעול השבור (פרק 7)")]
    public void TheAuthorFacingName_HandlesAnUntitledChapter_AndOneWhoseTitleIsItselfANumber(
        string language, string? title, int order, string expected)
        => Assert.Equal(expected, BookArtifactBlocks.AuthorFacingChapterName(language, order, title));

    /// <summary>
    /// A BARE-DIGIT TITLE RENDERS ALONE whether or not its value equals its position (the two cells fail
    /// independently): a digit-only manuscript imports with a prologue first, putting "8" at order 8.
    /// The prose rows still get the position. The last four rows are the other edge:
    /// <c>BookArtifactSelector.TitleNamesAnyChapterNumber</c> applies the question scanner's 0..9999
    /// clamp, so a negative, a five-digit heading or a date keeps the position.
    /// </summary>
    [Theory]
    [InlineData("en", "9", 8, "the author calls this chapter: 9")]
    [InlineData("en", "8", 8, "the author calls this chapter: 8")]
    [InlineData("en", "24", 0, "the author calls this chapter: 24")]
    [InlineData("en", "Low Tide", 6, "the author calls this chapter: Low Tide (chapter 7)")]
    [InlineData("he", "9", 8, "המחבר קורא לפרק הזה: 9")]
    [InlineData("he", "8", 8, "המחבר קורא לפרק הזה: 8")]
    [InlineData("he", "24", 0, "המחבר קורא לפרק הזה: 24")]
    [InlineData("he", "הגאות הנמוכה", 6, "המחבר קורא לפרק הזה: הגאות הנמוכה (פרק 7)")]
    [InlineData("en", "20260815", 4, "the author calls this chapter: 20260815 (chapter 5)")]
    [InlineData("en", "-5", 4, "the author calls this chapter: -5 (chapter 5)")]
    [InlineData("he", "20260815", 4, "המחבר קורא לפרק הזה: 20260815 (פרק 5)")]
    [InlineData("he", "99999", 4, "המחבר קורא לפרק הזה: 99999 (פרק 5)")]
    public void TheAuthorFacingName_RendersABareNumericTitleAlone_EvenWhenItDisagreesWithThePosition(
        string language, string? title, int order, string expected)
        => Assert.Equal(expected, BookArtifactBlocks.AuthorFacingChapterName(language, order, title));

    /// <summary>And an untitled chapter still gets the line on all three blocks, not just from the helper,
    /// in either answer language.</summary>
    [Theory]
    [InlineData("en", "the author calls this chapter: chapter 13")]
    [InlineData("he", "המחבר קורא לפרק הזה: פרק 13")]
    public void AnUntitledChapter_StillCarriesTheAuthorFacingName_OnEveryChapterScopedBlock(
        string language, string expected)
    {
        var blocks = ChapterScopedBlocks(language, order: 12, title: null);

        Assert.Equal(3, blocks.Count);
        foreach (var (name, block) in blocks)
        {
            Assert.True(
                block.Text.Contains(expected, StringComparison.Ordinal),
                $"the {name} block for an UNTITLED chapter at wire order 12, composed for a {language} " +
                $"answer, does not name it as the author's chapter 13 as '{expected}'; an untitled chapter " +
                $"is exactly the case where the number is the only thing the author can be given, so the " +
                $"frame around it is the whole line. Block text was:\n{block.Text}");
        }
    }

    /// <summary>
    /// The ambiguity note, which the model is instructed to CARRY INTO ITS ANSWER, states its numbers the
    /// way the author counts, not the way the wire does. It fires when the BOOK has two chapters named
    /// the same number: orders 4 and 5 are the author's chapters 5 and 6, and the author who wrote "5" is
    /// never told their question might have meant "4", a number no surface showed them.
    /// </summary>
    [Fact]
    public void TheAmbiguityNote_NamesTheAuthorsTwoChapters_NotTheWiresTwoOrders()
    {
        var both = new[]
        {
            new BookArtifactBlock(BookArtifactKind.ChapterText, new[] { "chapter-text:4" }, "four", 1),
            new BookArtifactBlock(BookArtifactKind.ChapterText, new[] { "chapter-text:5" }, "five", 1)
        };

        var ambiguity = new[]
        {
            new BookArtifactSelector.ChapterReferenceAmbiguity("chapter 5", new[] { 4, 5 }, 5)
        };

        var note = BookArtifactBlocks.ChapterNumberNote("en", ambiguity, both);

        Assert.NotNull(note);
        Assert.Contains("(chapters 5 and 6)", note!, StringComparison.Ordinal);

        // And it does not hand the model the raw orders it is asked not to speak.
        Assert.DoesNotContain("chapter 4", note, StringComparison.Ordinal);

        // The same property in Hebrew, with a second half: the note is written in the answer's language,
        // so it states the author's numbering AND carries no Latin "chapter N" for a Hebrew reader.
        var hebrew = BookArtifactBlocks.ChapterNumberNote("he", ambiguity, both);

        Assert.NotNull(hebrew);
        Assert.Contains("(פרקים 5 ו-6)", hebrew!, StringComparison.Ordinal);
        Assert.DoesNotContain("chapter", hebrew, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("פרק 4", hebrew, StringComparison.Ordinal);
    }

    /// <summary>
    /// The server half of a cross-stack pair; the client half is the "cross-stack pin" describe in
    /// <c>pagedraft-client/src/app/core/models/chat-artifact-ref.spec.ts</c>. Neither repo runs the
    /// other's suite, so both pin the SAME literal: <c>chapter-text:0</c> is the wire ref for the chapter
    /// the author calls chapter 1. This half fails if a ref or label stops carrying the raw order or a
    /// block stops naming the author's number; the client half, if <c>chapterDisplayNumber</c> stops
    /// adding one.
    /// </summary>
    [Fact]
    public void TheWireRefAndTheAuthorsNumber_AgreeAcrossTheStack()
    {
        const int order = WireOrderOfTheAuthorsFirstChapter;

        // (a) THE WIRE KEY IS THE RAW ORDER, for all three chapter-keyed vocabularies. The client parses
        //     these and matches them against chapter entities without arithmetic, so they may not move.
        Assert.Equal("chapter-text:0", BookArtifactRefs.ChapterText(order));
        Assert.Equal("chapter-brief:0", BookArtifactRefs.ChapterBrief(order));
        Assert.Equal("chapter-summary:0", BookArtifactRefs.ChapterSummary(order));

        // (b) THE MODEL-FACING LABEL CARRIES THE SAME NUMBER as the ref beside it: one chapter, one
        //     number, inside the prompt. Checked under both answer languages, because the ref and the
        //     label are what localizing the name line beside them may NOT move.
        foreach (var composedFor in new[] { "en", "he" })
        {
            var wireBlock = EscalatedWholeChapter(composedFor, order, "The Dark Harbour");
            Assert.Contains("ref=chapter-text:0", wireBlock.Text, StringComparison.Ordinal);
            Assert.Contains("[CHAPTER 0, whole chapter]", wireBlock.Text, StringComparison.Ordinal);
        }

        // (c) AND THE BLOCK ITSELF SAYS WHAT THE AUTHOR'S NUMBER FOR IT IS, on a line the model can copy.
        //     Without this, (a) and (b) are an honest wire the model reads out loud. The line is in the
        //     ANSWER's language, so the number the client's chip must agree with is pinned under both.
        var block = EscalatedWholeChapter("en", order, "The Dark Harbour");
        Assert.Contains(
            $"(chapter {AuthorsNumberForWireOrderZero})", block.Text, StringComparison.Ordinal);
        Assert.Contains(
            $"(פרק {AuthorsNumberForWireOrderZero})",
            EscalatedWholeChapter("he", order, "The Dark Harbour").Text, StringComparison.Ordinal);

        //     And the clause still points at that line, in both languages, so the model is told to use it.
        foreach (var language in new[] { "en", "he" })
        {
            var message = ProductChatPrompt.SystemMessage(language, bookAware: true);
            Assert.Contains(
                language == "he"
                    ? "בבלוק של כל פרק יש שורה עם השם שהמחבר משתמש בו"
                    : "Each chapter's block carries a line with the name the author has for it",
                message, StringComparison.Ordinal);
        }

        // (d) The client's side of the literal cannot be asserted here (no `chapterDisplayNumber`); the client
        //     spec asserts its chip renders AuthorsNumberForWireOrderZero for `chapter-text:0`. An assertion
        //     that 0 + 1 == 1 would be a tautology; (c) asserts a renderer's output, not addition.
    }
}
