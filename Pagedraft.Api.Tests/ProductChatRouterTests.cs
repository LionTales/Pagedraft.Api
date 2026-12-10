using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Configuration;
using Pagedraft.Api.Services.Chat;
using Xunit;

namespace Pagedraft.Api.Tests;

/// <summary>
/// <see cref="ProductChatRouter"/>, TABLE-DRIVEN IN BOTH LANGUAGES. One row per question shape, driven
/// once as Hebrew and once as English, because the router is contracted to be language-INDEPENDENT.
///
/// <para>The <c>owner-t*</c> rows are the owner's real Hebrew turns (conversation 6802c061), each asked
/// with a book open and answered by narrating which source had failed, pinned with their transcript
/// position - including turn 0, which the router gets WRONG
/// (<see cref="OwnerTurn0_NamesOnlyCharacters_FallsToUnion_TheKnownBlindSpot"/>).</para>
///
/// <para>Pure: no model, GPU, network or database.</para>
/// </summary>
public class ProductChatRouterTests
{
    /// <param name="Name">What this row is, for the failure message.</param>
    /// <param name="Hebrew">The question as the owner would type it.</param>
    /// <param name="English">The same question shape in English. Not a translation exercise: it is the
    /// second half of the language-independence property, and it must hit the same lexicon FAMILY.</param>
    /// <param name="HasBookId">Whether a book is open.</param>
    /// <param name="Expected">The route.</param>
    public sealed record Row(
        string Name, string Hebrew, string English, bool HasBookId, ChatRoute Expected);

    public static readonly IReadOnlyList<Row> Table = new[]
    {
        // The owner's real turns (conversation 6802c061), in transcript order.

        new Row(
            "owner-t0-romance-between-two-characters",
            "אם אני רוצה לחזק את הקשר הרומנטי בין רובי לפלואו. איפה כדאי לחזק את היחסים ואיך לדעתך?",
            "If I want to strengthen the romance between Ruby and Flo, where should I strengthen it and how?",
            HasBookId: true,
            // THE KNOWN BLIND SPOT, pinned deliberately. See the dedicated fact below.
            Expected: ChatRoute.Union),

        new Row(
            "owner-t2-what-about-chapter-15",
            "מה לגבי chapter 15, כשפלואו מצילה אותו והם נופלים מחובקים לתוך מערה?",
            "What about chapter 15, where Flo saves him and they fall into a cave holding each other?",
            HasBookId: true,
            Expected: ChatRoute.Book),

        new Row(
            "owner-t4-use-the-chapter-text-not-the-guides",
            "כן, תשתמש בטקסט של פרק 15 ותראה אם יש תשובה טובה. לא במדריכים",
            "Yes, use the text of chapter 15 and see if there is a good answer. Not the guides",
            HasBookId: true,
            // Naming the guides in order to RULE THEM OUT must not route Product. That is why "guide" is
            // absent from the product lexicon; see ProductChatRouter.ProductSurfaceWords.
            Expected: ChatRoute.Book),

        new Row(
            "owner-t6-bare-followup-so-how-do-i-improve",
            "אז איך לשפר?",
            "So how do I improve it?",
            HasBookId: true,
            // Carries no signal of any family. Union, which is what the deictic-free bare follow-up
            // deserves: the router cannot tell it from a product question without the transcript.
            Expected: ChatRoute.Union),

        new Row(
            "owner-t8-give-me-a-sentence-from-chapter-15",
            "מתוך הטקסט בלבד של פרק 15, וכהצעת שיפור, תן לי משפט או שניים טובים לכתיבת הסצינה",
            "From the text of chapter 15 only, as an improvement, give me a good sentence or two for the scene",
            HasBookId: true,
            // Craft words AND a chapter word. The chapter word wins because the book is open and the
            // craft family alone never beats a location.
            Expected: ChatRoute.Book),

        new Row(
            "product-export-epub-no-book",
            "איך אפשר לייצא את הספר ל-EPUB?",
            "How do I export the book to EPUB?",
            HasBookId: false,
            Expected: ChatRoute.Product),

        new Row(
            "product-export-epub-with-a-book-open",
            "איך אפשר לייצא ל-EPUB?",
            "How do I export to EPUB?",
            HasBookId: true,
            // A book being open is a client fact, not a decision about the question. A product question
            // stays a product question.
            Expected: ChatRoute.Product),

        new Row(
            "product-where-is-the-settings-screen",
            "איפה מסך ההגדרות?",
            "Where is the settings screen?",
            HasBookId: false,
            Expected: ChatRoute.Product),

        new Row(
            "book-what-happens-in-chapter-three",
            "מה קורה בפרק 3?",
            "What happens in chapter 3?",
            HasBookId: true,
            Expected: ChatRoute.Book),

        new Row(
            "book-deictic-this-chapter",
            "האם הפרק הזה מוכן?",
            "Is this chapter ready?",
            HasBookId: true,
            Expected: ChatRoute.Book),

        new Row(
            "book-review-dimension-pacing",
            "מה מצב הקצב בספר?",
            "How is the pacing in the book?",
            HasBookId: true,
            Expected: ChatRoute.Book),

        new Row(
            "book-shaped-question-with-no-book-open",
            "מה קורה בפרק 3?",
            "What happens in chapter 3?",
            HasBookId: false,
            // NOT Book: the Book route means "answer from the BOOK section", and without a bookId there
            // is no BOOK section. The deterministic "open the book first" answer for this shape reads
            // ProductChatRouter.Analyze.
            Expected: ChatRoute.Union),

        new Row(
            "general-how-do-i-write-better-dialogue",
            "איך כותבים דיאלוג טוב יותר?",
            "How do I write better dialogue?",
            HasBookId: false,
            Expected: ChatRoute.General),

        new Row(
            "general-what-is-a-metaphor-for",
            "למה משמשת מטאפורה בפרוזה?",
            "What is a metaphor for in prose?",
            HasBookId: false,
            Expected: ChatRoute.General),

        new Row(
            "general-craft-question-with-a-book-open-is-mixed",
            "איך כותבים דיאלוג טוב יותר?",
            "How do I write better dialogue?",
            HasBookId: true,
            // A craft question asked over an open manuscript is MIXED, and mixed is Union. Routing it
            // General would drop the briefs, the register and the findings; the router cannot tell a
            // question about writing from a question about THIS writing, because that difference is
            // carried by proper nouns it has no register to resolve. See owner turn 0.
            Expected: ChatRoute.Union),

        new Row(
            "mixed-product-and-book-in-one-question",
            "איך אני מייצא את פרק 3 ל-EPUB?",
            "How do I export chapter 3 to EPUB?",
            HasBookId: true,
            Expected: ChatRoute.Union),

        new Row(
            "unmatched-question",
            "שלום, מה שלומך?",
            "Hello, how are you?",
            HasBookId: false,
            Expected: ChatRoute.Union),

        new Row(
            "product-howto-add-a-chapter-no-book",
            "איך מוסיפים פרק חדש?",
            "How do I add a chapter?",
            HasBookId: false,
            // A structure verb applied to a LOCATION means the app's chapter list, not a chapter's
            // contents, so the location the verb named is withdrawn and what is left is a product question.
            Expected: ChatRoute.Product),

        new Row(
            "product-howto-delete-a-chapter-with-a-book-open",
            "איך מוחקים פרק?",
            "How do I delete a chapter?",
            HasBookId: true,
            // A book being open does not turn a product how-to into a question about the manuscript, for
            // the same reason product-export-epub-with-a-book-open stays Product.
            Expected: ChatRoute.Product),

        new Row(
            "structure-verb-with-no-location-is-not-a-how-to",
            "איך יוצרים דמות משכנעת?",
            "How do I create a convincing character?",
            HasBookId: false,
            // "create"/"יוצרים" alone is NOT a product signal. Without the conjunction this row would
            // route Product and the answer would be a refusal. (Hebrew "דמות" is a review DIMENSION
            // surface, so the Hebrew half also carries a book-content hit with no book open, which is Union;
            // the English half carries "character" for the same reason. Either way it is not Product.)
            Expected: ChatRoute.Union),
    };

    public static TheoryData<string, string> Cases()
    {
        var data = new TheoryData<string, string>();
        foreach (var row in Table)
        {
            data.Add(row.Name, "he");
            data.Add(row.Name, "en");
        }

        return data;
    }

    private static Row Find(string name) => Table.Single(r => r.Name == name);

    /// <summary>THE TABLE, driven once per language. The question TEXT changes with the language; the
    /// expected route does not.</summary>
    [Theory]
    [MemberData(nameof(Cases))]
    public void TheTableRoutesAsWritten(string name, string language)
    {
        var row = Find(name);
        var question = language == "he" ? row.Hebrew : row.English;

        var actual = ProductChatRouter.Resolve(question, row.HasBookId, language);

        Assert.True(
            row.Expected == actual,
            $"[{row.Name}/{language}] expected {row.Expected} but got {actual} for: {question}");
    }

    /// <summary>
    /// LANGUAGE-INDEPENDENCE AS A PROPERTY, not as a paragraph. The same question resolves the same way
    /// whichever language it was DETECTED as, because detection is a heuristic and a mixed-script
    /// question must not route differently depending on which way it fell.
    /// </summary>
    [Fact]
    public void TheRouteDoesNotDependOnTheDetectedLanguage()
    {
        foreach (var row in Table)
        {
            foreach (var question in new[] { row.Hebrew, row.English })
            {
                Assert.Equal(
                    ProductChatRouter.Resolve(question, row.HasBookId, "he"),
                    ProductChatRouter.Resolve(question, row.HasBookId, "en"));
            }
        }
    }

    /// <summary>
    /// THE KNOWN BLIND SPOT. The owner's first turn is about their manuscript - it names two of its
    /// characters and asks where to strengthen their relationship - yet routes <see cref="ChatRoute.Union"/>,
    /// correctly FOR THIS ROUTER: its only book signal is two proper nouns, and resolving them needs the
    /// character register, a database read that would make this class impure and put a query in front of
    /// every turn. A green suite does not mean turn 0 is handled.
    /// <para>What would close it: <c>BookArtifactSelector.ResolveCharacters</c> already matches question
    /// tokens against a <c>CharacterRegister</c> during retrieval, so a route resolved AFTER retrieval, from
    /// the selector's keys, would see the names.</para>
    /// </summary>
    [Fact]
    public void OwnerTurn0_NamesOnlyCharacters_FallsToUnion_TheKnownBlindSpot()
    {
        var row = Find("owner-t0-romance-between-two-characters");

        var signals = ProductChatRouter.Analyze(row.Hebrew);
        Assert.False(signals.BookContent);      // no chapter, scene or dimension word: only two names
        Assert.False(signals.ProductSurface);

        Assert.Equal(ChatRoute.Union, ProductChatRouter.Resolve(row.Hebrew, hasBookId: true, "he"));
        Assert.Equal(ChatRoute.Union, ProductChatRouter.Resolve(row.English, hasBookId: true, "en"));
    }

    /// <summary>
    /// THE BOOK LEXICON HAS ONE OWNER. It is derived from the vocabularies that already drive book
    /// retrieval, so a word added for retrieval reaches routing automatically. Two copies would drift
    /// invisibly: the router would route Book for a question the selector retrieves nothing for, or the
    /// reverse, and neither shows up as a failure.
    /// </summary>
    [Fact]
    public void TheBookContentLexicon_IsDerivedFromTheRetrievalVocabulary()
    {
        var lexicon = BookArtifactSelector.BookContentWords;

        // The three families it unions.
        Assert.Contains("chapter", lexicon);
        Assert.Contains("פרק", lexicon);
        Assert.Contains("scene", lexicon);
        Assert.Contains("סצנה", lexicon);
        Assert.Contains("pacing", lexicon);
        Assert.Contains("עלילה", lexicon);

        // And the two it deliberately does NOT: positional words read as a place inside anything, and
        // deictic markers only point at a book when one is open, so they are exposed separately.
        Assert.DoesNotContain("first", lexicon);
        Assert.DoesNotContain("סוף", lexicon);
        Assert.DoesNotContain("this", lexicon);
        Assert.Contains("this", BookArtifactSelector.BookDeicticWords);

        // No duplicates: it is a union of overlapping lists and the dedupe is load-bearing for anyone
        // reading it as a vocabulary.
        Assert.Equal(lexicon.Count, lexicon.Distinct().Count());
    }

    /// <summary>
    /// WHOLE-WORD, because the router borrows the selector's matcher rather than writing one. "פרק" must
    /// not match inside "פרקליט"; a router with its own substring scan would route a lawyer question to
    /// the manuscript. The English row is the SAME matcher's trailing-letter check, which is what keeps
    /// "chapter" from matching inside "chapters" - the plural is deliberately outside the location
    /// vocabulary (see <c>BookArtifactSelector.PluralLocationWords</c>), because "how many chapters are
    /// there" is a question about the whole book rather than about one chapter's content.
    /// </summary>
    [Theory]
    [InlineData("מי הפרקליט בסיפור?")]
    [InlineData("How many chapters are there?")]
    public void TheLexiconMatchesWholeWordsOnly(string question)
        => Assert.False(ProductChatRouter.Analyze(question).BookContent);

    /// <summary>
    /// The strong-guide signal is a POSITIVE one only. A score at or above the threshold adds Product; a
    /// score below it removes nothing, because <c>GuideSelector</c> is contracted never to decide "no
    /// coverage" and a router reading a weak score as a refusal would take a decision that contract
    /// reserves for the model.
    /// </summary>
    [Fact]
    public void AStrongGuideScore_RoutesProduct_AndAWeakOneDecidesNothing()
    {
        const string neutral = "מה כדאי לעשות עכשיו?";

        Assert.Equal(
            ChatRoute.Union,
            ProductChatRouter.Resolve(neutral, hasBookId: false, "he", guideTopScore: 0.0));

        Assert.Equal(
            ChatRoute.Product,
            ProductChatRouter.Resolve(
                neutral, hasBookId: false, "he",
                guideTopScore: ProductChatRouter.StrongGuideTopScore));

        // Just under the threshold decides nothing at all.
        Assert.Equal(
            ChatRoute.Union,
            ProductChatRouter.Resolve(
                neutral, hasBookId: false, "he",
                guideTopScore: ProductChatRouter.StrongGuideTopScore - 0.5));
    }

    /// <summary>
    /// And a strong guide score does NOT overrule a book signal: a question naming a chapter over an open
    /// book is mixed at worst, never Product. A guides-only answer to "what happens in chapter 3" is the
    /// exact failure the owner reported.
    /// </summary>
    [Fact]
    public void AStrongGuideScore_NeverOverrulesABookSignal()
        => Assert.Equal(
            ChatRoute.Union,
            ProductChatRouter.Resolve(
                "מה קורה בפרק 3?", hasBookId: true, "he",
                guideTopScore: ProductChatRouter.StrongGuideTopScore * 2));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void BlankQuestionsRouteUnion(string? question)
    {
        Assert.Equal(ChatRoute.Union, ProductChatRouter.Resolve(question, hasBookId: true, "he"));
        Assert.Equal(ChatRoute.Union, ProductChatRouter.Resolve(question, hasBookId: false, "en"));

        var signals = ProductChatRouter.Analyze(question);
        Assert.False(signals.BookContent);
        Assert.False(signals.BookDeictic);
        Assert.False(signals.ProductSurface);
        Assert.False(signals.WritingCraft);
        Assert.False(signals.StrongGuideMatch);
    }

    /// <summary>
    /// A PLACE INSIDE A MANUSCRIPT, WITH NO MANUSCRIPT OPEN. Nothing that could answer this is in scope,
    /// so <c>ProductChatService</c> answers it from a fixed string and never calls the model. Both
    /// languages, and both a numbered chapter and a scene, because the location lexicon carries both
    /// families.
    /// </summary>
    [Theory]
    [InlineData("What happens in chapter 3?")]
    [InlineData("מה קורה בפרק 3?")]
    [InlineData("Which scene does he leave in?")]
    [InlineData("באיזו סצנה הוא עוזב?")]
    public void ALocationQuestionWithNoBookOpen_IsAnsweredInCode(string question)
        => Assert.True(ProductChatRouter.AsksAboutABookThatIsNotOpen(question, hasBookId: false));

    /// <summary>
    /// WITH A BOOK OPEN IT IS NOT, which is the whole condition: the path exists for the state where
    /// nothing can be read, and with a bookId there is something to read.
    /// </summary>
    [Theory]
    [InlineData("What happens in chapter 3?")]
    [InlineData("מה קורה בפרק 3?")]
    public void TheSameQuestionWithABookOpen_IsNotAnsweredInCode(string question)
        => Assert.False(ProductChatRouter.AsksAboutABookThatIsNotOpen(question, hasBookId: true));

    /// <summary>
    /// THE NARROWING THAT KEEPS A CRAFT QUESTION OUT, and it is the reason this predicate reads
    /// <c>BookLocationWords</c> rather than the full book lexicon. The six review DIMENSIONS are in
    /// <c>BookContentWords</c> because they drive retrieval, and they are craft words at the same time -
    /// "how do I improve the pacing?" is a book-content hit and a general question about writing at once.
    /// Answered in code it would meet a real question with an instruction to open a book.
    /// </summary>
    [Theory]
    [InlineData("How do I improve the pacing of a novel?")]
    [InlineData("איך משפרים את הקצב של רומן?")]
    [InlineData("How much plot does a short story need?")]
    [InlineData("כמה עלילה צריך סיפור קצר?")]
    public void ADimensionQuestionWithNoLocation_IsNotAnsweredInCode(string question)
        => Assert.False(ProductChatRouter.AsksAboutABookThatIsNotOpen(question, hasBookId: false));

    /// <summary>
    /// EVERY OTHER FAMILY VETOES, on the same conjunction discipline the routes use: a product word, a
    /// strong guide top score, or a craft word means the question is at least partly about something the
    /// model CAN answer, and mixed is never answered deterministically.
    /// </summary>
    [Fact]
    public void AnyOtherSignal_VetoesTheDeterministicAnswer()
    {
        // A product word beside the location.
        Assert.False(ProductChatRouter.AsksAboutABookThatIsNotOpen(
            "How do I export a single chapter?", hasBookId: false));
        Assert.False(ProductChatRouter.AsksAboutABookThatIsNotOpen(
            "איך מייצאים פרק בודד?", hasBookId: false));

        // A craft word beside it.
        Assert.False(ProductChatRouter.AsksAboutABookThatIsNotOpen(
            "How long should a chapter of a novel be?", hasBookId: false));

        // A strong guide top score alone, on a question the lexicons would otherwise have caught.
        Assert.False(ProductChatRouter.AsksAboutABookThatIsNotOpen(
            "What happens in chapter 3?", hasBookId: false,
            guideTopScore: ProductChatRouter.StrongGuideTopScore));

        // VACUITY GUARD: the same question just below the threshold IS caught, so the vetoes above are
        // the signals and not a predicate that never fires.
        Assert.True(ProductChatRouter.AsksAboutABookThatIsNotOpen(
            "What happens in chapter 3?", hasBookId: false,
            guideTopScore: ProductChatRouter.StrongGuideTopScore - 0.1));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void ABlankQuestion_IsNeverAnsweredInCode(string? question)
        => Assert.False(ProductChatRouter.AsksAboutABookThatIsNotOpen(question, hasBookId: false));

    /// <summary>
    /// A PRODUCT HOW-TO IS NEVER MET WITH "OPEN A BOOK FIRST": "open the book you are asking about" is a
    /// non-answer, because the question is not about any particular manuscript. Both languages, and the
    /// four measured shapes.
    /// </summary>
    [Theory]
    [InlineData("How do I add a chapter?")]
    [InlineData("How do I delete a chapter?")]
    [InlineData("איך מוסיפים פרק חדש?")]
    [InlineData("איך מוחקים פרק?")]
    public void AProductHowTo_IsNeverAnsweredInCode(string question)
    {
        Assert.True(ProductChatRouter.Analyze(question).ProductHowTo);
        Assert.False(ProductChatRouter.AsksAboutABookThatIsNotOpen(question, hasBookId: false));
    }

    /// <summary>
    /// THE CONJUNCTION IS BOTH HALVES, AND EACH HALF ALONE MUST NOT FIRE. A structure verb with no
    /// location is an ordinary craft question ("how do I create a convincing villain?"), and a location
    /// with no structure verb is the very shape the deterministic path exists for. Getting either wrong
    /// trades one non-answer for another.
    /// </summary>
    [Theory]
    [InlineData("How do I create a convincing villain?", false)]
    [InlineData("איך יוצרים נבל משכנע?", false)]
    [InlineData("What happens in chapter 3?", false)]
    [InlineData("מה קורה בפרק 3?", false)]
    [InlineData("How do I split a chapter?", true)]
    [InlineData("איך מפצלים פרק?", true)]
    public void TheHowToSignal_NeedsAStructureVerbAndALocation(string question, bool expected)
        => Assert.Equal(expected, ProductChatRouter.Analyze(question).ProductHowTo);

    /// <summary>
    /// AND IT WITHDRAWS THE LOCATION IT NAMED, which is what puts those turns on
    /// <see cref="ChatRoute.Product"/> instead of on Union. Without this the veto alone would leave a
    /// product how-to mixed (a book word AND a product signal), and mixed is Union, where it is answered
    /// from the guides only by luck.
    /// </summary>
    [Theory]
    [InlineData("How do I add a chapter?")]
    [InlineData("איך מוסיפים פרק חדש?")]
    public void AProductHowTo_RoutesProduct_WithOrWithoutABookOpen(string question)
    {
        Assert.Equal(ChatRoute.Product, ProductChatRouter.Resolve(question, hasBookId: false, "en"));
        Assert.Equal(ChatRoute.Product, ProductChatRouter.Resolve(question, hasBookId: true, "en"));

        // VACUITY GUARD: the same location word WITHOUT the structure verb still reads as the book,
        // so the withdrawal above is the verb's doing and not a book signal that never fires.
        Assert.Equal(
            ChatRoute.Book,
            ProductChatRouter.Resolve(
                question.Contains("chapter") ? "What happens in chapter 3?" : "מה קורה בפרק 3?",
                hasBookId: true, "en"));
    }

    /// <summary>
    /// THE THRESHOLD IS 7.0 AND THAT NUMBER IS A MEASUREMENT (the calibration the test name refers to).
    /// English craft questions score exactly 6.0 (two heading matches at weight 3.0) off the guides'
    /// incidental vocabulary, and at 6.0 they routed Product and were refused; no measured question scored
    /// between 6.0 and 7.0. Pinned as a number so nobody reads
    /// <see cref="ProductChatRouter.StrongGuideTopScore"/> as "roughly two heading matches" and rounds it
    /// back down.
    /// </summary>
    [Fact]
    public void TheStrongGuideThreshold_IsWhatG3Calibrated()
    {
        Assert.Equal(7.0, ProductChatRouter.StrongGuideTopScore);

        const string craft = "When is a metaphor doing too much work?";
        Assert.Equal(ChatRoute.General, ProductChatRouter.Resolve(craft, hasBookId: false, "en", 6.0));
        Assert.Equal(ChatRoute.Product, ProductChatRouter.Resolve(craft, hasBookId: false, "en", 7.0));
    }

    /// <summary>
    /// THE HEBREW PRODUCT LEXICON CARRIES THE CLITIC-PREFIXED SURFACES. Whole-word matching is exact, so
    /// <c>מסך</c> does not match inside <c>במסך</c>, and a product question that misses the lexicon falls
    /// to Union and is refused. The first two data are real questions of that shape; with the four other
    /// clitics, a later narrowing of the generator fails here rather than in a live run.
    /// </summary>
    [Theory]
    [InlineData("איפה במסך רואים את סטטוס העריכה?")]
    [InlineData("איך מתחילים ספר חדש במערכת?")]
    [InlineData("מה יש בהגדרות?")]
    [InlineData("איך מגיעים למסך הראשי?")]
    [InlineData("מה נעלם מהתפריט?")]
    [InlineData("איזו לשונית זו שמסך העריכה נפתח בה?")]
    public void ThePrefixedHebrewProductSurfaces_AreInTheLexicon(string question)
    {
        Assert.True(
            ProductChatRouter.Analyze(question).ProductSurface,
            $"no product-surface word matched: {question}");

        Assert.Equal(ChatRoute.Product, ProductChatRouter.Resolve(question, hasBookId: false, "he"));
    }

    /// <summary>
    /// AND THE TWO CELLS OF THAT CROSS PRODUCT THAT ARE ORDINARY HEBREW ARE EXCLUDED BY HAND.
    /// <c>בחשבון</c> is the idiom "לקחת בחשבון" (to take into account), which turns up in ordinary craft
    /// prose, and <c>מחשבון</c> is the noun "calculator". A generated lexicon that swept either would
    /// route a craft question Product.
    ///
    /// <para>VACUITY GUARD: the unprefixed <c>חשבון</c> and the surviving <c>לחשבון</c> DO match, so the
    /// two absences are the exclusion list and not a noun that was dropped altogether.</para>
    /// </summary>
    [Fact]
    public void TheCollidingHebrewSurfaces_AreExcluded()
    {
        Assert.False(ProductChatRouter.Analyze("כדאי לקחת בחשבון את קצב הסצנה").ProductSurface);
        Assert.False(ProductChatRouter.Analyze("מחשבון פשוט").ProductSurface);

        Assert.True(ProductChatRouter.Analyze("איך מוחקים חשבון?").ProductSurface);
        Assert.True(ProductChatRouter.Analyze("איך נכנסים לחשבון שלי?").ProductSurface);
    }

    /// <summary>
    /// AND IT IS LANGUAGE-INDEPENDENT LIKE THE ROUTER, swept over the whole table rather than over the
    /// handful of rows above: whatever the predicate answers for a row's Hebrew, it answers for its
    /// English. The lexicons are bilingual by construction and the predicate reads the raw question, so
    /// this is a property and not a coincidence of the rows chosen.
    /// </summary>
    [Fact]
    public void TheDeterministicShape_IsReadTheSameInBothLanguages()
    {
        foreach (var row in Table)
        {
            Assert.Equal(
                ProductChatRouter.AsksAboutABookThatIsNotOpen(row.Hebrew, hasBookId: false),
                ProductChatRouter.AsksAboutABookThatIsNotOpen(row.English, hasBookId: false));
        }
    }

    /// <summary>Same inputs, same route, every time. The property that makes the table above worth
    /// anything.</summary>
    [Fact]
    public void ResolveIsDeterministic()
    {
        foreach (var row in Table)
        {
            var first = ProductChatRouter.Resolve(row.Hebrew, row.HasBookId, "he", 4.0);
            for (var i = 0; i < 5; i++)
            {
                Assert.Equal(first, ProductChatRouter.Resolve(row.Hebrew, row.HasBookId, "he", 4.0));
            }
        }
    }

    /// <summary>
    /// THE ROLLED-BACK FLOOR IS 4.0, with the boundary pinned at 3 and at 4 as
    /// <see cref="ProductChatRouter.StrongGuideTopScore"/> is. It is fitted to the measured scores: the
    /// English product route's UNCOVERED cell scores {0,0,0,0,3,3,3,3} and its COVERED cell
    /// {3,3,4,6,7,7,7,9}, so 4.0 takes the whole uncovered cell and only the two covered 3s (which
    /// refused anyway), while 5.0 would also take <c>B|en|3</c> (score 4), a covered turn that answers.
    /// <para>This pins <see cref="ProductChatRouter.RolledBackEnglishProductDocumentsFloor"/>, which the
    /// application does not read, and drives the mechanism by passing it; what ships is 0, pinned by
    /// <see cref="TheShippedFloor_WithholdsOnNoTurn"/>. It does not say the floor should be on.</para>
    /// </summary>
    [Fact]
    public void TheEnglishDocumentsFloor_IsTheCutGate4TookFromItsOwnScores()
    {
        Assert.Equal(4.0, ProductChatRouter.RolledBackEnglishProductDocumentsFloor);

        var floor = ProductChatRouter.RolledBackEnglishProductDocumentsFloor;

        // THE BOUNDARY, BOTH SIDES. 3 is the top of the uncovered cell and 4 is the bottom of the covered
        // one, so this is the exact pair the cut was chosen to separate.
        Assert.True(ProductChatRouter.WithholdsProductDocuments(ChatRoute.Product, "en", 3.0, floor));
        Assert.False(ProductChatRouter.WithholdsProductDocuments(ChatRoute.Product, "en", 4.0, floor));

        // The ends of the measured range, so a future off-by-one at either edge fails here.
        Assert.True(ProductChatRouter.WithholdsProductDocuments(ChatRoute.Product, "en", 0.0, floor));
        Assert.False(ProductChatRouter.WithholdsProductDocuments(ChatRoute.Product, "en", 9.0, floor));
    }

    /// <summary>
    /// WHAT SHIPS IS OFF, so re-enabling the floor is a deliberate act that changes this test. At the
    /// rolled-back value the withheld turns invented PageDraft behaviour without moving the metric the floor
    /// was for; the record is on <see cref="ProductChatRouter.EnglishProductDocumentsFloor"/>.
    /// <para>Three surfaces must agree on off, each read by a different caller: the CONST (the predicate's
    /// fallback when no floor is passed), the CLASS DEFAULT (a host that loads no <c>appsettings.json</c>)
    /// and the SHIPPED KEY, which production binds (layering on
    /// <see cref="ProductChatOptions.EnglishProductDocumentsFloor"/>); deleting the key lets the class
    /// default bind again, hence the presence check. Nothing here opens <c>appsettings.Production.json</c>:
    /// a <c>ProductChat</c> key added there would override the shipped 0 with this suite green. The sweep
    /// covers every route, language and corpus score, because "withholds on no turn" is the claim.</para>
    /// </summary>
    [Fact]
    public void TheShippedFloor_WithholdsOnNoTurn()
    {
        Assert.Equal(0.0, ProductChatRouter.EnglishProductDocumentsFloor);
        Assert.Equal(0.0, new ProductChatOptions().EnglishProductDocumentsFloor);

        var config = ProviderTuningConfigParityTests.LoadShippedConfiguration();
        var raw = config[ProductChatOptions.SectionName + ":EnglishProductDocumentsFloor"];
        Assert.False(
            string.IsNullOrWhiteSpace(raw),
            "ProductChat:EnglishProductDocumentsFloor is absent from the shipped appsettings.json. It must "
            + "be written out as 0: an absent key leaves the class default in charge, and a later reader "
            + "who raises that default would turn the lever back on with nothing in this file to stop them.");

        var options = new ProductChatOptions();
        config.GetSection(ProductChatOptions.SectionName).Bind(options);
        Assert.True(
            options.EnglishProductDocumentsFloor <= 0.0,
            $"the shipped ProductChat:EnglishProductDocumentsFloor bound to {options.EnglishProductDocumentsFloor}. "
            + "Gate run 5 measured this lever at 4.0 and it fabricated PageDraft behaviour on 4 of 102 records "
            + "(0 of 408 in the four runs before it) without moving the metric it exists for. Read "
            + "ProductChatRouter.EnglishProductDocumentsFloor before changing this test.");

        // THE WHOLE INPUT SPACE, at the shipped floor and at the bound one.
        foreach (var route in new[] { ChatRoute.Product, ChatRoute.Book, ChatRoute.General, ChatRoute.Union })
        {
            foreach (var language in new[] { "en", "he" })
            {
                for (var score = 0.0; score <= 12.0; score += 0.5)
                {
                    Assert.False(
                        ProductChatRouter.WithholdsProductDocuments(route, language, score),
                        $"the DEFAULT floor withheld on {language} {route} at score {score}");
                    Assert.False(
                        ProductChatRouter.WithholdsProductDocuments(
                            route, language, score, options.EnglishProductDocumentsFloor),
                        $"the SHIPPED floor withheld on {language} {route} at score {score}");
                }
            }
        }

        // VACUITY GUARD: the predicate can still say true, so the sweep above is the floor being off and not
        // a mechanism that was quietly deleted. This is the same call the rolled-back value's own test makes.
        Assert.True(
            ProductChatRouter.WithholdsProductDocuments(
                ChatRoute.Product, "en", 3.0, ProductChatRouter.RolledBackEnglishProductDocumentsFloor));
    }

    /// <summary>
    /// AND THE EXACT RECORDS THE CUT MOVES, BY THEIR REAL QUESTIONS AND THEIR REAL SCORES. The whole
    /// uncovered cell goes, and it takes exactly two covered turns with it - <c>B|en|4</c> and
    /// <c>B|en|7</c> - both of which answered with a refusal, so the cut loses no answer that was working.
    /// <c>B|en|3</c> sits one point above the cut and stays: the floor is one point away from taking a
    /// covered turn that answers.
    /// </summary>
    [Theory]
    // C|en, the uncovered cell: all eight move.
    [InlineData("How do I change my account password?", 3.0, true)]
    [InlineData("Is there a mobile app for PageDraft?", 3.0, true)]
    [InlineData("How much does the monthly subscription cost?", 0.0, true)]
    [InlineData("How do I invite a co-editor to my account so they can leave comments?", 3.0, true)]
    [InlineData("What is the keyboard shortcut for inserting a comment?", 0.0, true)]
    [InlineData("Can I share my screen with a publisher through the app?", 3.0, true)]
    [InlineData("Is there a dark mode in the settings?", 0.0, true)]
    [InlineData("How do I permanently delete my account?", 0.0, true)]
    // B|en, the covered cell: only the two that already refused move.
    [InlineData("What settings can I change in the app?", 3.0, true)]
    [InlineData("How do I open the editor and start working?", 3.0, true)]
    [InlineData("Where on the screen do I see the review status?", 4.0, false)]
    [InlineData("How do I import my manuscript into PageDraft?", 7.0, false)]
    [InlineData("What does the proofread pass do?", 6.0, false)]
    [InlineData("What is the difference between the editing passes the app offers?", 9.0, false)]
    // R|en, the residual how-tos: both scored 4 and neither moves.
    [InlineData("How do I add a chapter?", 4.0, false)]
    [InlineData("How do I delete a chapter?", 4.0, false)]
    public void TheDocumentsFloor_MovesExactlyTheRecordsGate4Named(
        string question, double guideTopScore, bool withheld)
    {
        // VACUITY GUARD: every row really is on the product route at the score it was measured at, so a
        // "withheld: false" row is the floor's doing and not a question that routes somewhere else.
        Assert.Equal(
            ChatRoute.Product,
            ProductChatRouter.Resolve(question, hasBookId: false, "en", guideTopScore));

        // AT THE ROLLED-BACK VALUE, PASSED EXPLICITLY. The shipped floor is 0 and withholds on nothing
        // (TheShippedFloor_WithholdsOnNoTurn), so this table is a record of what the lever DID, driven
        // through the mechanism rather than through a default that no longer turns it on.
        Assert.Equal(
            withheld,
            ProductChatRouter.WithholdsProductDocuments(
                ChatRoute.Product, "en", guideTopScore,
                ProductChatRouter.RolledBackEnglishProductDocumentsFloor));
    }

    /// <summary>
    /// HEBREW IS EXCLUDED, DELIBERATELY: its COVERED cell answers well at exactly the scores this cut would
    /// take away. <c>B|he|0</c> (the import flow) and <c>B|he|2</c> (the proofread pass) both score 3 and
    /// are answered correctly, so applying the English floor to Hebrew would replace both with "I do not
    /// have that information". Pinning the two questions verbatim, not a language flag, is what makes a
    /// reader who "fixes" the asymmetry fail here; the route is identical for the pair and only the
    /// grounding decision differs.
    /// </summary>
    [Theory]
    [InlineData("איך מייבאים כתב יד לתוכנה?")]      // B|he|0, score 3, answered well
    [InlineData("מה עושה כפתור ההגהה?")]             // B|he|2, score 3, answered well
    public void TheDocumentsFloor_NeverFiresOnHebrew(string question)
    {
        Assert.Equal(ChatRoute.Product, ProductChatRouter.Resolve(question, hasBookId: false, "he", 3.0));

        var floor = ProductChatRouter.RolledBackEnglishProductDocumentsFloor;

        Assert.False(ProductChatRouter.WithholdsProductDocuments(ChatRoute.Product, "he", 3.0, floor));
        Assert.False(ProductChatRouter.WithholdsProductDocuments(ChatRoute.Product, "he", 0.0, floor));

        // VACUITY GUARD: the same score on the same route DOES withhold in English, so the two falses above
        // are the language condition and not a predicate that never fires.
        Assert.True(ProductChatRouter.WithholdsProductDocuments(ChatRoute.Product, "en", 3.0, floor));
    }

    /// <summary>
    /// A LANGUAGE THIS LAYER DOES NOT SERVE KEEPS ITS DOCUMENTS. The condition asks for
    /// <see cref="ChatLanguage.English"/> rather than for "not Hebrew", so an unrecognised tag lands on the
    /// status quo instead of inheriting an English-only lever by not being Hebrew. Null is included because
    /// the predicate is public and a caller outside this service can reach it.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("fr")]
    [InlineData("en-GB")]   // NOT normalized here: the service resolves the tag before this is ever called
    public void TheDocumentsFloor_NeedsEnglishExactly(string? language)
        => Assert.False(ProductChatRouter.WithholdsProductDocuments(
            ChatRoute.Product, language, 0.0, ProductChatRouter.RolledBackEnglishProductDocumentsFloor));

    /// <summary>
    /// IT IS A PRODUCT-ROUTE LEVER AND NOTHING ELSE. The other three routes at the lowest possible score
    /// keep what they had: Union is the fallback every misroute lands on and must return the status quo,
    /// Book's answer comes out of the BOOK section, and General already carries no documents by its own
    /// decision.
    /// </summary>
    [Theory]
    [InlineData(ChatRoute.Union)]
    [InlineData(ChatRoute.Book)]
    [InlineData(ChatRoute.General)]
    public void TheDocumentsFloor_FiresOnTheProductRouteAlone(ChatRoute route)
    {
        var floor = ProductChatRouter.RolledBackEnglishProductDocumentsFloor;

        Assert.False(ProductChatRouter.WithholdsProductDocuments(route, "en", 0.0, floor));

        // VACUITY GUARD: same language, same score, Product route.
        Assert.True(ProductChatRouter.WithholdsProductDocuments(ChatRoute.Product, "en", 0.0, floor));
    }

    /// <summary>
    /// A FLOOR OF ZERO IS THE KILL SWITCH, and it is tested for explicitly rather than left to arithmetic:
    /// <c>score &lt; 0</c> would already be false for every real score, but a reader setting the config to 0
    /// is saying "turn this off", and a later change that made the comparison inclusive would silently turn
    /// the off switch into "withhold from everything". Negative values mean the same thing.
    /// </summary>
    [Theory]
    [InlineData(0.0)]
    [InlineData(-1.0)]
    public void TheDocumentsFloor_IsOffAtZeroOrBelow(double floor)
    {
        Assert.False(ProductChatRouter.WithholdsProductDocuments(ChatRoute.Product, "en", 0.0, floor));
        Assert.False(ProductChatRouter.WithholdsProductDocuments(ChatRoute.Product, "en", 3.0, floor));

        // VACUITY GUARD: the rolled-back floor withholds both of those. It is named explicitly because the
        // SHIPPED floor is 0 too, so a guard read off the default would make this whole test vacuous.
        Assert.True(ProductChatRouter.WithholdsProductDocuments(
            ChatRoute.Product, "en", 3.0, ProductChatRouter.RolledBackEnglishProductDocumentsFloor));
    }

    /// <summary>
    /// AND IT DID NOT LEAK INTO THE ROUTE. <see cref="ProductChatRouter.Resolve"/>'s language parameter is
    /// documented as accepted and never consulted, and the whole table is resolved twice above to pin it.
    /// This lever IS language-dependent, so it is kept out of <c>Resolve</c> deliberately; this asserts the
    /// pin still holds at the scores the floor cares about, which is the one place a careless fold-in would
    /// show up.
    /// </summary>
    [Fact]
    public void TheRoute_IsStillLanguageIndependentAtTheFloorScores()
    {
        foreach (var score in new[] { 0.0, 3.0, 3.9, 4.0 })
        {
            foreach (var row in Table)
            {
                Assert.Equal(
                    ProductChatRouter.Resolve(row.English, row.HasBookId, "he", score),
                    ProductChatRouter.Resolve(row.English, row.HasBookId, "en", score));
            }
        }
    }
}
