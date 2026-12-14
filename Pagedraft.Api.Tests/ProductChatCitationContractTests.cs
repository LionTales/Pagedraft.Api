using System;
using System.Collections.Generic;
using System.Linq;
using Pagedraft.Api.Services.Chat;
using Xunit;

namespace Pagedraft.Api.Tests;

/// <summary>
/// The artifact-citation contract: the instruction that decides whether the model writes a citation,
/// and the parser that reads it. A parser test alone cannot see the instruction failing, so both are
/// pinned here; the prompt's history is in <c>docs/PRODUCT_CHAT_PROMPT_ATTEMPTS.md</c>.
///
/// <para>Exactly one sentence about the citation line reaches the model. The parser strips a refused
/// whole-line citation only when its token has a shape no sentence produces (an uncarried artifact
/// ref, an invented guide anchor) or the line names nothing; an ordinary word after the label is left
/// where it was, because deleting a line the reader is reading is the worse failure.</para>
///
/// <para>Pure: no model, no GPU, no network, no database.</para>
/// </summary>
public class ProductChatCitationContractTests
{
    private static readonly string[] Carried =
    {
        "export", "faq", "chapter-text:3", "chapter-brief:3", "status:review", "register"
    };

    /// <summary>
    /// The book-less citation sentence and the book-aware one are never both in the message: they name
    /// different labels, vocabularies and scopes, and the model follows the narrower one that arrives
    /// last.
    /// </summary>
    [Theory]
    [InlineData("en", "naming the ids you used", "naming what you actually used")]
    [InlineData("he", "שמציינת את המזהים שהשתמשת בהם", "שמציינת את מה שבאמת השתמשת בו")]
    public void TheBookAwareMessage_CarriesExactlyOneCitationSentence(
        string language, string phaseASentence, string bookAwareSentence)
    {
        var bookAware = ProductChatPrompt.SystemMessage(language, bookAware: true);

        Assert.DoesNotContain(phaseASentence, bookAware, StringComparison.Ordinal);
        Assert.Contains(bookAwareSentence, bookAware, StringComparison.Ordinal);

        // VACUITY GUARD: phase A's sentence IS reachable, and is the ONLY one, when no book is in scope.
        var bookless = ProductChatPrompt.SystemMessage(language, bookAware: false);
        Assert.Contains(phaseASentence, bookless, StringComparison.Ordinal);
        Assert.DoesNotContain(bookAwareSentence, bookless, StringComparison.Ordinal);
    }

    /// <summary>
    /// Exactly ONE occurrence of the label-shape instruction, counted rather than sampled, so "one rule
    /// reaches the model" is checked rather than eyeballed.
    /// </summary>
    [Theory]
    [InlineData("en", "line of the form")]
    [InlineData("he", "בשורה בצורה")]
    public void OnlyOneSentence_DescribesTheShapeOfTheCitationLine(string language, string template)
    {
        foreach (var bookAware in new[] { false, true })
        {
            var message = ProductChatPrompt.SystemMessage(language, bookAware);
            var occurrences = Occurrences(message, template);

            Assert.True(occurrences == 1,
                $"expected exactly one citation-line template in the {language} " +
                $"{(bookAware ? "book-aware" : "book-less")} message, found {occurrences}");
        }
    }

    /// <summary>
    /// The book-aware sentence says three things a wrong citation gets wrong: WHERE the ref comes from
    /// (the artifact's own header, not a guess at a nearby number), that a guide is named by its ID ALONE
    /// (an invented heading anchor points at the retrieval index), and that refs live on that line and
    /// not in the prose (a finding's raw guid otherwise lands in a sentence).
    /// </summary>
    [Theory]
    [InlineData("en", "by the ref in its own header", "by its id alone", "not in your sentences")]
    [InlineData("he", "לפי המזהה שבכותרת שלו", "לפי המזהה שלו בלבד", "ולא למשפטים שלך")]
    public void TheBookAwareCitationSentence_ScopesWhereEachRefComesFrom(
        string language, string fromTheHeader, string idAlone, string notInProse)
    {
        var message = ProductChatPrompt.SystemMessage(language, bookAware: true);

        Assert.Contains(fromTheHeader, message, StringComparison.Ordinal);
        Assert.Contains(idAlone, message, StringComparison.Ordinal);
        Assert.Contains(notInProse, message, StringComparison.Ordinal);
    }

    /// <summary>
    /// The message says what a ref IS, not only where it goes: an internal key the author never sees.
    /// The clause that says the bracketed labels are internal also covers refs, rather than the
    /// place-rule being stated a second time (prohibition stacking; see
    /// <c>docs/PRODUCT_CHAT_PROMPT_ATTEMPTS.md</c>).
    ///
    /// <para>Both halves are asserted TOGETHER: the identity clause adds to the place-rule and must not
    /// displace it. Whether the model stops quoting refs is a rate, not something a test can assert.</para>
    /// </summary>
    [Theory]
    [InlineData("en", "The refs are internal too and the author never sees them either",
                      "not in your sentences")]
    [InlineData("he", "גם המזהים פנימיים והמחבר אינו רואה גם אותם",
                      "ולא למשפטים שלך")]
    public void TheBookAwareMessage_SaysWhatARefIs_AsWellAsWhereItBelongs(
        string language, string whatARefIs, string whereItBelongs)
    {
        var bookAware = ProductChatPrompt.SystemMessage(language, bookAware: true);

        Assert.Contains(whatARefIs, bookAware, StringComparison.Ordinal);
        Assert.Contains(whereItBelongs, bookAware, StringComparison.Ordinal);

        // VACUITY GUARD: phase A carries neither, so this is the book-aware swap and not a fragment that
        // is present in every message regardless.
        var bookless = ProductChatPrompt.SystemMessage(language, bookAware: false);
        Assert.DoesNotContain(whatARefIs, bookless, StringComparison.Ordinal);
        Assert.DoesNotContain(whereItBelongs, bookless, StringComparison.Ordinal);
    }

    /// <summary>
    /// The round trip in both directions, over a composition that actually trims. A model can cite the
    /// artifact it used without guessing only while the two sets agree: every acceptable artifact ref is
    /// VISIBLE in the composed instruction, and no ref the trim withheld is visible or acceptable.
    /// </summary>
    [Fact]
    public void TheAcceptableRefs_AndTheRefsVisibleInThePrompt_AreTheSameSet()
    {
        var blocks = new[]
        {
            Block(BookArtifactKind.Status, "status:review"),
            Block(BookArtifactKind.BookBrief, "book-brief"),
            Block(BookArtifactKind.ChapterText, "chapter-text:5"),
            Block(BookArtifactKind.ChapterBrief, "chapter-brief:1", rank: 9),
            Block(BookArtifactKind.ChapterBrief, "chapter-brief:2", rank: 1),
            Block(BookArtifactKind.Finding, "finding:" + Guid.Empty.ToString("D"))
        };

        // A budget tight enough that the cascade really runs, so this is asserted on SURVIVORS.
        var composed = ProductChatBudget.Compose(
            "en", new[] { Guide("export"), Guide("faq") }, Array.Empty<ProductChatTurn>(),
            "What happens in chapter 5?", budgetTokens: 900, blocks, "Salt and Rope");

        Assert.True(composed.Trimmed, "the fixture must exercise the trim, or it pins nothing about drops");

        var artifactRefs = composed.AcceptableReferences
            .Where(BookArtifactRefs.LooksLikeArtifactRef)
            .ToList();

        Assert.NotEmpty(artifactRefs);   // VACUITY GUARD

        foreach (var reference in artifactRefs)
            Assert.Contains($"ref={reference}", composed.Instruction, StringComparison.Ordinal);

        foreach (var dropped in composed.DroppedBookRefs)
        {
            Assert.DoesNotContain($"ref={dropped}", composed.Instruction, StringComparison.Ordinal);
            Assert.DoesNotContain(dropped, composed.AcceptableReferences);
        }
    }

    /// <summary>
    /// The label the book-aware prompt asks for parses, in both languages and both shapes. "Sources" is
    /// what the line is called once it can name a chapter or a status, not only a guide.
    /// </summary>
    [Theory]
    [InlineData("Miriam lights the lamp.\nSources: chapter-text:3, export")]
    [InlineData("Miriam lights the lamp.\n**Sources:** chapter-text:3, export")]
    [InlineData("Miriam lights the lamp. (Sources: chapter-text:3, export)")]
    [InlineData("מרים מדליקה את המנורה.\nמקורות: chapter-text:3, export")]
    [InlineData("מרים מדליקה את המנורה. מקורות: chapter-text:3, export")]
    public void TheSourcesLabel_Parses_InBothLanguagesAndBothShapes(string answer)
    {
        var (prose, refs) = ProductChatCitations.Extract(answer, Carried);

        Assert.Equal(new[] { "export", "chapter-text:3" }, refs);
        Assert.DoesNotContain("ources:", prose, StringComparison.Ordinal);
        Assert.DoesNotContain("מקורות:", prose, StringComparison.Ordinal);
    }

    /// <summary>
    /// The phase-A "Guides:" label is still accepted, so a model falling back to it out of habit keeps
    /// its citation.
    /// </summary>
    [Theory]
    [InlineData("Prose.\nGuides: chapter-text:3, export")]
    [InlineData("פרוזה.\nמדריכים: chapter-text:3, export")]
    public void ThePhaseALabel_StillParses_WithArtifactRefs(string answer)
    {
        var (_, refs) = ProductChatCitations.Extract(answer, Carried);

        Assert.Equal(new[] { "export", "chapter-text:3" }, refs);
    }

    /// <summary>
    /// A prefixed form of the "Sources" label is prose: the Hebrew "במקורות:" ("in the sources") and the
    /// English "in the sources:" contain the label as a substring, and only the preceding-character guard
    /// tells them apart.
    /// </summary>
    [Theory]
    [InlineData("הכול מוסבר במקורות: export")]
    [InlineData("כפי שכתוב המקורות: export")]
    [InlineData("That is described in the sources: export")]
    public void APrefixedFormOfTheNewLabel_IsNotACitation(string answer)
    {
        var (prose, refs) = ProductChatCitations.Extract(answer, Carried);

        Assert.Equal(answer, prose);
        Assert.Equal(Carried.Length, refs.Count);
    }

    /// <summary>
    /// A visible citation line naming an artifact ref that was never carried (<c>chapter-brief:5</c> for
    /// a brief the trim withheld) is refused AND removed from the prose, so the author never reads a
    /// source the answer was not given. The refs still degrade to the full carried set.
    /// </summary>
    [Theory]
    [InlineData("התקצירים אינם מזכירים צוללת.\nמדריכים: chapter-brief:5", "התקצירים אינם מזכירים צוללת.")]
    [InlineData("The briefs do not mention it.\nSources: chapter-brief:5", "The briefs do not mention it.")]
    [InlineData("The briefs do not mention it.\nSources: status:summary", "The briefs do not mention it.")]
    public void AWholeLineCitation_NamingAnUncarriedArtifactRef_IsNotPublished(
        string answer, string expectedProse)
    {
        var (prose, refs) = ProductChatCitations.Extract(answer, Carried);

        Assert.Equal(expectedProse, prose);
        Assert.Equal(Carried, refs);   // the honest fallback, unchanged
    }

    /// <summary>
    /// An INVENTED GUIDE ANCHOR in the visible citation line is not published. Not merely cosmetic:
    /// <c>GuideSelector</c> scores H1/H2 headings, so a fabricated anchor points at a retrieval key. The
    /// prompt says a guide is named by its id alone; this is the belt for when it is not obeyed.
    /// </summary>
    [Fact]
    public void AWholeLineCitation_NamingAnInventedGuideAnchor_IsNotPublished()
    {
        const string answer =
            "הסקירה אינה מעודכנת.\nמדריכים: whole-book-review#למה_עריכה_התפתחותית_הופכת_ללא_עדכנית";

        var (prose, refs) = ProductChatCitations.Extract(answer, Carried);

        Assert.Equal("הסקירה אינה מעודכנת.", prose);
        Assert.Equal(Carried, refs);
    }

    /// <summary>
    /// A whole-line label followed by an ordinary WORD is left exactly where it was: a rule strong enough
    /// to find scaffolding by meaning is strong enough to delete a sentence someone is reading. The two
    /// tests above fire only on SHAPES no sentence in either language produces.
    /// </summary>
    [Theory]
    [InlineData("Some prose.\nGuides: nonexistent-guide")]
    [InlineData("Some prose.\nGuides: none of them cover this")]
    [InlineData("טקסט.\nמדריכים: אין מדריך שמכסה את זה")]
    public void AWholeLineCitation_NamingSomethingThatIsNotARefShape_IsStillLeftAlone(string answer)
    {
        var (prose, refs) = ProductChatCitations.Extract(answer, Carried);

        Assert.Equal(answer, prose);
        Assert.Equal(Carried, refs);
    }

    /// <summary>
    /// A citation line with nothing in it (the label, maybe a separator, no id) is not published.
    /// <c>Tokenize</c> returns an EMPTY list for that tail, not null, so it passes the "did anything
    /// parse" check with no token for the fabrication strip to judge; without its own branch the line
    /// falls through between the two guards and is published verbatim.
    ///
    /// <para>The refs still degrade to the full carried set. Both languages are pinned because the label
    /// is a different string in each.</para>
    /// </summary>
    [Theory]
    [InlineData("Export writes a DOCX.\n\nGuides: ,", "Export writes a DOCX.")]
    [InlineData("Export writes a DOCX.\n\nGuides:", "Export writes a DOCX.")]
    [InlineData("Export writes a DOCX.\n\n**Guides:** ,", "Export writes a DOCX.")]
    [InlineData("הייצוא מפיק DOCX.\n\nמדריכים: ,", "הייצוא מפיק DOCX.")]
    [InlineData("הייצוא מפיק DOCX.\n\nמקורות:", "הייצוא מפיק DOCX.")]
    public void AWholeLineCitation_NamingNothingAtAll_IsNotPublished(string answer, string expectedProse)
    {
        var (prose, refs) = ProductChatCitations.Extract(answer, Carried);

        Assert.Equal(expectedProse, prose);
        Assert.Equal(Carried, refs);   // the honest fallback, unchanged
    }

    /// <summary>
    /// The empty-line strip cannot reach a sentence: once the tail holds one word, the leave-it-alone rule
    /// of <see cref="AWholeLineCitation_NamingSomethingThatIsNotARefShape_IsStillLeftAlone"/> applies.
    /// Pinned on the shape closest to the empty one, so the floor cannot creep from "no word" to "no id".
    /// </summary>
    [Fact]
    public void AWholeLineCitation_NamingOneOrdinaryWord_IsStillLeftAlone()
    {
        const string answer = "Export writes a DOCX.\n\nGuides: none";

        var (prose, refs) = ProductChatCitations.Extract(answer, Carried);

        Assert.Equal(answer, prose);
        Assert.Equal(Carried, refs);
    }

    /// <summary>
    /// An answer that is ONLY an empty citation line keeps its text, the never-empty floor every strip in
    /// <c>Extract</c> carries: an empty answer is worse than scaffolding.
    /// </summary>
    [Fact]
    public void AnAnswerThatIsNothingButAnEmptyCitationLine_IsLeftAlone()
    {
        const string answer = "Guides: ,";

        var (prose, refs) = ProductChatCitations.Extract(answer, Carried);

        Assert.Equal(answer, prose);
        Assert.Equal(Carried, refs);
    }

    /// <summary>
    /// The parser reads the LAST line, so a model that emits its citation line and then adds another
    /// paragraph strands the line mid-answer. Position proves nothing there, so the SHAPE has to, and the
    /// bar is the strictest in the class: the label and NOTHING but refs this turn actually carried.
    /// </summary>
    [Fact]
    public void AStrandedCitationLine_IsRemoved_AndItsRefsAreUsed()
    {
        const string answer =
            "The briefs cover chapters 0 to 2.\n" +
            "Sources: chapter-brief:3, export\n" +
            "Let me know if you want the full text of one of them.";

        var (prose, refs) = ProductChatCitations.Extract(answer, Carried);

        Assert.Equal(new[] { "export", "chapter-brief:3" }, refs);
        Assert.Equal(
            "The briefs cover chapters 0 to 2.\n" +
            "Let me know if you want the full text of one of them.",
            prose);
    }

    /// <summary>
    /// A stranded line carrying a token that is neither a carried ref nor the tolerated language tag is
    /// left alone, whole. This keeps the
    /// scan above out of prose; it is the same Guard C the inline shape uses, so the tolerance cannot
    /// drift between the two.
    /// </summary>
    [Theory]
    [InlineData("Prose.\nGuides: export is the one that covers this.\nMore prose.")]
    [InlineData("Prose.\nSources: export, epub-export\nMore prose.")]
    public void AStrandedLineThatIsNotPurelyRefs_IsLeftAlone(string answer)
    {
        var (prose, refs) = ProductChatCitations.Extract(answer, Carried);

        Assert.Equal(answer, prose);
        Assert.Equal(Carried, refs);
    }

    /// <summary>
    /// No citation shape can widen a citation: across the accepted, stranded, fabricated and empty shapes
    /// above, the returned refs are always a subset of what this turn actually carried.
    /// </summary>
    [Fact]
    public void NoAcceptedCitation_EverNamesSomethingThatWasNotCarried()
    {
        var shapes = new[]
        {
            "Prose.\nSources: chapter-text:3, export",
            "Prose. (Sources: chapter-text:3)",
            "Prose.\nמקורות: register",
            "Prose.\nSources: chapter-brief:5",
            "Prose.\nGuides: whole-book-review#invented",
            "Prose.\nSources: chapter-text:3, export\nStill talking.",
            "Prose.\nGuides: nonexistent-guide",
            "Prose.\nSources: ,",
            "Prose with no citation at all."
        };

        Assert.NotEmpty(shapes);   // VACUITY GUARD

        foreach (var shape in shapes)
        {
            var (_, refs) = ProductChatCitations.Extract(shape, Carried);

            Assert.All(refs, reference => Assert.Contains(reference, Carried));
        }
    }

    /// <summary>
    /// An answer that cites nothing survives intact. The General route asks for no citation line, so
    /// this is the normal shape of a whole route's traffic. Two separate facts: the PROSE comes back
    /// untouched (the last sentence of an uncited answer is not scaffolding), and the refs fall back to
    /// the full carried set, the deliberate fail-safe direction rather than a wrong citation.
    ///
    /// <para>The multi-line cases matter because the parser reads the LAST non-blank line, a walk a
    /// one-line fixture does not exercise.</para>
    /// </summary>
    [Theory]
    [InlineData("Export runs from the book menu and produces a DOCX.")]
    [InlineData("Export runs from the book menu.\nIt produces a DOCX.\n")]
    [InlineData("הייצוא מופעל מתפריט הספר ומפיק קובץ DOCX.")]
    [InlineData("הייצוא מופעל מתפריט הספר.\nהוא מפיק קובץ DOCX.\n")]
    public void AnAnswerWithNoCitationLine_KeepsItsProse_AndFallsBackToTheCarriedSet(string answer)
    {
        var (prose, refs) = ProductChatCitations.Extract(answer, Carried);

        Assert.Equal(answer, prose);
        Assert.Equal(Carried, refs);
    }

    /// <summary>
    /// Under the cite-nothing miss policy the same answer cites nothing: the references are what the
    /// reply NAMED, and a reply that named nothing has none. The fixtures are the ones above on purpose,
    /// identical inputs one argument apart, so the pair reads as one policy switch.
    ///
    /// <para>A refusal has no citation line, and the default fallback would put the whole selection's
    /// chips under a sentence saying the answer is not there. Which routes use this policy is
    /// <c>ProductChatService</c>'s decision, pinned in <c>ProductChatRoutedAnswerTests</c>. The prose
    /// must still survive untouched: citing less licenses deleting nothing.</para>
    /// </summary>
    [Theory]
    [InlineData("Export runs from the book menu and produces a DOCX.")]
    [InlineData("Export runs from the book menu.\nIt produces a DOCX.\n")]
    [InlineData("הייצוא מופעל מתפריט הספר ומפיק קובץ DOCX.")]
    [InlineData("הייצוא מופעל מתפריט הספר.\nהוא מפיק קובץ DOCX.\n")]
    public void AnAnswerWithNoCitationLine_CitesNothing_UnderTheCiteNothingPolicy(string answer)
    {
        var (prose, refs) = ProductChatCitations.Extract(
            answer, Carried, ProductChatCitations.MissPolicy.CiteNothingWhenNothingIsNamed);

        Assert.Equal(answer, prose);
        Assert.Empty(refs);

        // VACUITY GUARD: the policy narrows a MISS and nothing else. An answer that names a carried guide
        // still cites it under the very same policy, so the emptiness above is the miss and not a switch
        // that turns citations off.
        var (_, named) = ProductChatCitations.Extract(
            answer + "\nGuides: export", Carried,
            ProductChatCitations.MissPolicy.CiteNothingWhenNothingIsNamed);
        Assert.Equal(new[] { "export" }, named);
    }

    /// <summary>
    /// Every way of naming nothing agrees under the policy, which the single <c>missResult</c> local in
    /// <c>Extract</c> guarantees: an empty answer, no line at all, a line naming only refs this turn never
    /// carried, a label with no id after it, and a stranded line whose tokens all miss. They leave
    /// <c>Extract</c> through different returns, so a policy read at only some of them fails here.
    /// </summary>
    [Theory]
    [InlineData("")]
    [InlineData("Export runs from the book menu.")]
    [InlineData("Export runs from the book menu.\nGuides: chapter-brief:5")]
    [InlineData("Export runs from the book menu.\nGuides: ,")]
    [InlineData("Guides: nothing-selected\nExport runs from the book menu.")]
    public void EveryShapeThatNamesNothing_CitesNothing_UnderTheCiteNothingPolicy(string answer)
    {
        var (_, refs) = ProductChatCitations.Extract(
            answer, Carried, ProductChatCitations.MissPolicy.CiteNothingWhenNothingIsNamed);

        Assert.Empty(refs);

        // VACUITY GUARD: every one of these shapes returns the carried set under the DEFAULT policy, so the
        // emptiness above is the policy and not inputs that cite nothing anyway.
        var (_, fallback) = ProductChatCitations.Extract(answer, Carried);
        Assert.Equal(Carried, fallback);
    }

    /// <summary>
    /// With nothing licensed, the answer cites nothing: the state <c>ProductChatService</c> puts the
    /// General route in. The fallback returns the acceptable set, so handing the parser the surviving
    /// guides there would put chips for unused guides under every general answer. The prose must still
    /// survive.
    /// </summary>
    [Theory]
    [InlineData("Dialogue reads faster when the beats carry the blocking.")]
    [InlineData("דיאלוג נקרא מהר יותר כשהפעולות נושאות את התנועה.")]
    public void WithNoAcceptableReferences_TheAnswerCitesNothing_AndKeepsItsProse(string answer)
    {
        var (prose, refs) = ProductChatCitations.Extract(answer, Array.Empty<string>());

        Assert.Equal(answer, prose);
        Assert.Empty(refs);

        // VACUITY GUARD: the same call WITH a carried set does return something, so the emptiness above is
        // the licensing and not a parser that returns nothing for every input.
        var (_, carriedRefs) = ProductChatCitations.Extract(answer, Carried);
        Assert.NotEmpty(carriedRefs);
    }

    /// <summary>
    /// A model that writes a citation line anyway, on a turn that licenses none, cannot manufacture one:
    /// the subset property of <see cref="NoAcceptedCitation_EverNamesSomethingThatWasNotCarried"/> on the
    /// empty set. On the General route Show attributes an answer to no source, so a habitual
    /// "Guides: faq" must not become a chip.
    /// </summary>
    [Fact]
    public void WithNoAcceptableReferences_AHabitualCitationLine_NamesNothing()
    {
        var (_, refs) = ProductChatCitations.Extract(
            "Dialogue reads faster when the beats carry the blocking.\nGuides: faq",
            Array.Empty<string>());

        Assert.Empty(refs);
    }

    /// <summary>
    /// A KNOWN, DELIBERATELY UNCLOSED RESIDUAL: a habitual "Guides: export" on a turn that carried nothing
    /// yields no chip but is still left in the prose, because <c>LooksFabricated</c> tests the TOKEN's
    /// shape and <c>export</c> has an ordinary word's shape. Pinned as the current truth so a change to
    /// it is a decision, not an accident.
    ///
    /// <para>Do not widen the strip to "the carried set was empty": that also deletes "Guides: none of
    /// them cover this", an ordinary sentence. The reasoning is in <c>ProductChatCitations</c> beside the
    /// strip.</para>
    /// </summary>
    [Fact]
    public void WithNoAcceptableReferences_AHabitualCitationLine_IsStillPublished_KnownResidual()
    {
        const string prose = "I do not have that information.";
        var (answer, refs) = ProductChatCitations.Extract(
            prose + "\nGuides: export", Array.Empty<string>());

        // The half that IS closed: nothing is cited.
        Assert.Empty(refs);

        // The half that is not: the line is still there. Asserted so the day it changes, it changes here.
        Assert.Contains("Guides: export", answer, StringComparison.Ordinal);

        // VACUITY GUARD: a turn that DID carry the guide accepts the line, takes it OUT of the prose and
        // returns the chip, so the publication above is the empty carried set and not a parser that never
        // strips anything.
        var (carriedProse, carriedRefs) = ProductChatCitations.Extract(
            prose + "\nGuides: export", Carried);
        Assert.Equal(prose, carriedProse);
        Assert.Contains("export", carriedRefs);

        // AND THE SHAPE RULE STILL FIRES ON AN EMPTY SET: a token that cannot be prose in either language
        // is stripped even here, so the residual above is scoped to word-shaped ids and is not "the strip
        // is dead whenever the set is empty".
        var (strippedProse, _) = ProductChatCitations.Extract(
            prose + "\nGuides: chapter-brief:5", Array.Empty<string>());
        Assert.Equal(prose, strippedProse);
    }

    private static int Occurrences(string haystack, string needle)
    {
        var count = 0;
        var at = haystack.IndexOf(needle, StringComparison.Ordinal);
        while (at >= 0)
        {
            count++;
            at = haystack.IndexOf(needle, at + needle.Length, StringComparison.Ordinal);
        }

        return count;
    }

    private static GuideDocument Guide(string id = "export", string lang = "en")
        => new(id, "stage", "author", "2026-01-01", lang, $"50-{id}.{lang}.md", 50,
               new[] { "# Export" }, $"Body of {id}.");

    private static BookArtifactBlock Block(
        BookArtifactKind kind, string reference, string text = "artifact text", double rank = 0)
        => new(kind, new[] { reference }, $"=== ARTIFACT ref={reference} ===\n{text}", rank);
}
