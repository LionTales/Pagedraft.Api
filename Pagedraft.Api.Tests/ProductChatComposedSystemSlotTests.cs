using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Pagedraft.Api.Models.Dtos;
using Pagedraft.Api.Services.Ai;
using Pagedraft.Api.Services.Ai.Contracts;
using Pagedraft.Api.Services.Chat;
using Xunit;

namespace Pagedraft.Api.Tests;

/// <summary>
/// The composed system slot: the string a provider is actually handed, measured through the real
/// <see cref="AiRouter"/> and <see cref="PromptFactory"/>, driven by the real
/// <see cref="ProductChatService"/>. Asserting on <c>ProductChatPrompt.SystemMessage(...)</c> cannot show
/// which of its outputs reaches the model: <c>PromptFactory</c> sees only the task type and language and cannot know a
/// turn carries a book, so a book-scoped turn is observed here at the provider boundary.
///
/// <para>No model, GPU, network or database: the provider is a capturing double and the book reader a
/// stub; everything from <c>ProductChatService.AnswerAsync</c> down to <see cref="ResolvedAiRequest"/>
/// is the shipped path.</para>
///
/// <para><see cref="BookAwareEn"/> and <see cref="BookAwareHe"/> are literal copies of the composed
/// book-aware message, so a deliberate wording change fails them. Update them in the same commit, never by
/// pasting <c>ProductChatPrompt.SystemMessage(...)</c>'s output, which makes the assertion a tautology.</para>
/// </summary>
public class ProductChatComposedSystemSlotTests
{
    // The composed book-aware system message: the head, the book grounding rule, the book-aware citation line. Written
    // out rather than assembled from the production constants, because an assertion built from the pieces
    // the code under test uses cannot notice a piece going missing.

    private const string BookAwareEn =
        "You are Show, the PageDraft product assistant. You write in the first person, warmly and " +
        "briefly, and you open each reply from what was actually asked. " +
        "Answer ONLY from the guide content provided below. " +
        "Do not use outside knowledge about PageDraft, and never state a setting, button, screen or " +
        "behavior that the provided guides do not state. " +
        "If the guides do not address the question, say so plainly. If another topic they DO cover is " +
        "genuinely relevant, name it and its guide id; if none is, a bare refusal is the whole " +
        "answer. Do not assemble a guess out of partially relevant material. " +
        "State it as a gap in the guides, not as a fact about the product: do not say that PageDraft " +
        "lacks the thing or does not support it. And do not describe what the guides say about a topic " +
        "they do not address, not even to report what they mention about it. " +
        "If the question is about the content or state of the user's own book (its characters, its " +
        "plot, what a specific chapter says, what a review found), answer it from the BOOK section " +
        "below and from nothing else; the rule above about the guides governs questions about " +
        "PageDraft itself. A guide may still help explain how the product works, but it does not stand " +
        "in for what the book artifacts themselves say. " +
        "You are writing to the AUTHOR of this book; the names in these artifacts are " +
        "the people in it. " +
        "Every book artifact carries a ref in its header, and what you say about the book is what those " +
        "artifacts say. The chapter briefs are SUMMARIES of the chapters, so where they do not cover " +
        "something, say that the briefs do not mention it; whether it happens in the book is something " +
        "they cannot tell you. " +
        "A chapter given to you as 'whole chapter' is that chapter's complete text, so for that one " +
        "chapter you can say what it does and does not contain. A chapter given to you as 'EXCERPT' is " +
        "part of it, so there say what the parts you could read do and do not mention. Each of those " +
        "covers its own chapter and no other. Those bracketed labels are for you and the author never " +
        "sees them, so only your own sentence carries that difference to them. The refs are internal " +
        "too and the author never sees them either, and so are their numbers. Each chapter's block " +
        "carries a line with the name the author has for it; name a chapter by copying that line. " +
        "The status artifact gives counts and states, not lists: a count of chapters that are behind is " +
        "what you know, which chapters they are is something it does not say, and where it names a " +
        "reason, that reason is this book's reason. Give its numbers exactly as written. When what the " +
        "question needs is missing or out of date, the answer is that state plus the next step it calls " +
        "for. " +
        "A note in the BOOK section about what the question could have meant belongs in the answer: do " +
        "what the note says, and where it does not say what to do, ask about what remains unclear " +
        "before answering about a particular chapter. " +
        "End your reply with a line of the form 'Sources: <ref>, <ref>' and nothing else on that line, " +
        "naming what you actually used: a guide by its id alone, and a book artifact by the ref in its " +
        "own header, for example 'Sources: chapter-text:7, status:review'. Refs belong on that line and " +
        "not in your sentences, where a finding is named by its dimension. " +
        "Answer in English, because the question is in English, even where a guide you used is in " +
        "another language.";

    private const string BookAwareHe =
        "אתה שואו, העוזר של PageDraft. אתה כותב בגוף ראשון, בחום ובקצרה, ופותח כל תשובה ממה שנשאלת. " +
        "ענה אך ורק מתוך תוכן המדריכים שמופיע למטה. " +
        "אל תשתמש בידע חיצוני על PageDraft, ולעולם אל תציין הגדרה, כפתור, מסך או התנהגות שאינם כתובים " +
        "במדריכים שניתנו. " +
        "אם המדריכים אינם עונים על השאלה, אמור זאת במפורש. אם יש נושא אחר שהם כן מכסים ורלוונטי " +
        "לשאלה, ציין אותו לפי המזהה שלו; אם אין, די בסירוב בלבד. אל תרכיב ניחוש מתוך חומר שרק חלקית " +
        "רלוונטי. " +
        "נסח זאת כפער במדריכים ולא כעובדה על המוצר: אל תאמר ש-PageDraft אינו תומך בכך. ואל תתאר מה " +
        "המדריכים אומרים על נושא שאינם עוסקים בו, גם לא כדי לציין מה מוזכר בהם לגביו. " +
        "אם השאלה נוגעת לתוכן או למצב של הספר של המשתמש (הדמויות שבו, העלילה, מה כתוב בפרק מסוים, מה " +
        "סקירה מצאה), ענה עליה מתוך מקטע הספר שמופיע למטה ומשום מקור אחר; הכלל שלמעלה לגבי המדריכים " +
        "חל על שאלות על PageDraft עצמו. מדריך עדיין יכול לעזור להסביר איך המוצר עובד, אך הוא אינו " +
        "מחליף את מה שפריטי הספר עצמם אומרים. " +
        "אתה כותב אל המחבר של הספר הזה; השמות שבפריטים האלה הם הדמויות " +
        "שבו. " +
        "לכל פריט של הספר יש מזהה בכותרת שלו, ומה שאתה אומר על הספר הוא מה שהפריטים האלה אומרים. " +
        "תקצירי הפרקים הם סיכומים של הפרקים, ולכן כאשר הם אינם מכסים משהו, אמור שהתקצירים אינם מזכירים " +
        "זאת; האם זה קורה בספר הוא דבר שהם אינם יכולים לומר לך. " +
        "פרק שניתן לך כ'whole chapter' הוא הטקסט המלא של אותו פרק, ולכן לגבי אותו פרק בלבד תוכל לומר " +
        "מה יש בו ומה אין בו. פרק שניתן לך כ'EXCERPT' הוא חלק ממנו, ולכן שם אמור מה החלקים שהצלחת " +
        "לקרוא מזכירים ומה אינם מזכירים. כל אחד מהם חל על הפרק שלו ולא על פרק אחר. התוויות בסוגריים " +
        "נועדו לך והמחבר אינו רואה אותן, ולכן רק המשפט שלך מעביר אליו את ההבחנה הזו. גם המזהים " +
        "פנימיים והמחבר אינו רואה גם אותם, וגם לא את המספרים שבהם. בבלוק של כל פרק יש שורה עם השם " +
        "שהמחבר משתמש בו; ציין פרק בהעתקת השורה הזו. " +
        "פריט הסטטוס נותן מספרים ומצבים ולא רשימות: מספר הפרקים שמפגרים מאחור הוא מה שידוע לך, אילו " +
        "פרקים אלה הוא אינו אומר, וכאשר הוא נוקב בסיבה, הסיבה הזו היא הסיבה של הספר הזה. מסור את " +
        "המספרים שלו בדיוק כפי שהם כתובים. כאשר מה שהשאלה צריכה חסר או אינו מעודכן, התשובה היא המצב " +
        "הזה יחד עם הצעד הבא שהוא מחייב. " +
        "הערה במקטע הספר על מה שהשאלה יכלה להתכוון אליו שייכת לתשובה: עשה מה שההערה אומרת, וכאשר היא " +
        "אינה אומרת מה לעשות, שאל על מה שנותר לא ברור לפני שתענה על פרק מסוים. " +
        "סיים את התשובה בשורה בצורה 'מקורות: <מזהה>, <מזהה>' ובלי דבר נוסף באותה שורה, שמציינת את מה " +
        "שבאמת השתמשת בו: מדריך לפי המזהה שלו בלבד, ופריט של הספר לפי המזהה שבכותרת שלו, לדוגמה " +
        "'מקורות: chapter-text:7, status:review'. המזהים שייכים לשורה הזו ולא למשפטים שלך, שבהם ממצא " +
        "נקרא לפי הממד שלו. " +
        "השב בעברית, כי השאלה נשאלה בעברית, גם אם מדריך שהשתמשת בו כתוב בשפה אחרת.";

    private sealed class CapturingProvider : IAiAnalysisProvider
    {
        public ResolvedAiRequest? Captured { get; private set; }

        public Task<AiResponse> CompleteAsync(ResolvedAiRequest request, CancellationToken ct = default)
        {
            Captured = request;
            return Task.FromResult(new AiResponse
            {
                Content = "An answer.", Provider = "Fake", Model = request.Selection.Model
            });
        }
    }

    /// <param name="routingEnabled">
    /// Whether the router's answer is applied. Defaults to false although <c>appsettings.json</c> ships
    /// <c>true</c>: the literals above are byte-identity fences around the Union message, and a harness
    /// that switched them to a routed message would make them moving targets. Routed tests pass true.
    /// </param>
    private static (ProductChatService Service, CapturingProvider Provider) ChatOverTheRealRouter(
        IBookChatContextReader? bookContext = null, bool routingEnabled = false)
    {
        var provider = new CapturingProvider();
        var options = ProductChatBudgetTests.AiConfig();
        options.DefaultProvider = "Fake";
        Assert.NotNull(options.FeatureModels);
        options.FeatureModels["ProductChat"] = new FeatureModelOptions { Provider = "Fake", Model = "fake-model" };

        // The tuning key is provider-scoped, so routing at "Fake" needs AiConfig's Ollama_ProductChat window
        // copied to Fake_ProductChat. Without it the turn composes against a far smaller budget and every
        // book artifact below the undroppable statuses is trimmed before the provider sees it.
        Assert.NotNull(options.ProviderSettings);
        options.ProviderSettings["Fake_ProductChat"] = options.ProviderSettings["Ollama_ProductChat"];

        // The real router and factory: which system message reaches the provider is decided there, because
        // PromptFactory sees only the task type, so a substitute would take that decision out of the test.
        var router = new AiRouter(
            Options.Create(options),
            new PromptFactory(),
            new Dictionary<string, IAiAnalysisProvider> { ["Fake"] = provider });

        var guides = new GuidesCorpusReader(
            ProductChatCorpusTests.RealGuidesDirectory(),
            ProductChatCorpusTests.NullLoggerFor<GuidesCorpusReader>());

        var service = new ProductChatService(
            guides, router, Options.Create(options),
            bookContext ?? new ProductChatBudgetTests.ThrowingBookChatContextReader(),
            ProductChatCorpusTests.NullLoggerFor<ProductChatService>(),
            capture: null,
            productChatOptions: Options.Create(new ProductChatOptions { RoutingEnabled = routingEnabled }));

        return (service, provider);
    }

    private static IBookChatContextReader BookReader(params BookArtifactBlock[] blocks)
        => BookReader(BookArtifactSelector.BookQuestionKeys.Empty, blocks);

    private static IBookChatContextReader BookReader(
        BookArtifactSelector.BookQuestionKeys keys, params BookArtifactBlock[] blocks)
        => new ProductChatBudgetTests.StubBookChatContextReader(
            new BookChatContext("Salt and Rope", blocks, keys,
                                Array.Empty<string>(), Array.Empty<int>(), Array.Empty<int>()));

    // Rendered through the production renderer, not hand-written, so the fixture's artifact header cannot
    // drift from the real header shape.
    private static BookArtifactBlock Status()
        => BookArtifactBlocks.Statuses(null, null, null);

    /// <summary>
    /// With no book in scope, the slot a provider receives is phase A's, character for character, in both
    /// languages. Asserted at the provider boundary, one layer below
    /// <c>ProductChatPrompt.SystemMessage</c>, where the caller's override lands.
    /// </summary>
    [Theory]
    [InlineData("How do I export my book?", ProductChatBookPromptTests.ShippedGroundingEn)]
    [InlineData("איך מייצאים את הספר שלי?", ProductChatBookPromptTests.ShippedGroundingHe)]
    public async Task WithNoBookId_TheProviderReceives_PhaseAsSystemMessage_ByteForByte(
        string question, string expected)
    {
        var (service, provider) = ChatOverTheRealRouter();

        await service.AnswerAsync(new ProductChatRequest(question), CancellationToken.None);

        Assert.NotNull(provider.Captured);
        Assert.Equal(expected, provider.Captured!.SystemMessage);
    }

    /// <summary>
    /// With no book in scope, the caller's override equals what <c>PromptFactory</c> returns, so it is a
    /// no-op rather than a parallel copy of phase A's wording. It holds because both strings come from
    /// <c>ProductChatPrompt.SystemMessage</c>, not because the caller skips the override without a book.
    /// </summary>
    [Theory]
    [InlineData("How do I export my book?", "en")]
    [InlineData("איך מייצאים את הספר שלי?", "he")]
    public async Task WithNoBookId_TheOverride_IsAnIdentityOnTheFactorysOutput(string question, string language)
    {
        var (service, provider) = ChatOverTheRealRouter();

        await service.AnswerAsync(new ProductChatRequest(question), CancellationToken.None);

        var (factorySystemMessage, _) = new PromptFactory().GetPrompt(AiTaskType.ProductChat, language);
        Assert.Equal(factorySystemMessage, provider.Captured!.SystemMessage);
    }

    /// <summary>
    /// A book-scoped turn's system slot carries the book-aware rule, literally. <c>PromptFactory</c>
    /// derives its message from the task type and language alone, which cannot say that a turn carries a book, so its
    /// own message here is the book-less one.
    /// </summary>
    [Theory]
    [InlineData("What happens to Miriam in chapter 4?", BookAwareEn)]
    [InlineData("מה קורה למרים בפרק 4?", BookAwareHe)]
    public async Task WithABookId_TheProviderReceives_TheBookAwareSystemMessage_Literally(
        string question, string expected)
    {
        var (service, provider) = ChatOverTheRealRouter(BookReader(Status()));

        await service.AnswerAsync(
            new ProductChatRequest(question, BookId: Guid.NewGuid()), CancellationToken.None);

        Assert.NotNull(provider.Captured);
        Assert.Equal(expected, provider.Captured!.SystemMessage);
    }

    /// <summary>
    /// A book-scoped payload never carries the book refusal beside the grounding rule: the two contradict,
    /// and a prompt holding both leaves the choice to the model. Checked over the whole payload, system
    /// slot plus instruction, because the refusal can win from the slot while the grounding rule sits in
    /// the user message.
    /// </summary>
    [Theory]
    [InlineData("What happens to Miriam in chapter 4?",
        "answer in the first person to this effect: 'I can only see a book while it is open.",
                "answer it from the BOOK section below")]
    [InlineData("מה קורה למרים בפרק 4?", "ענה בגוף ראשון במשמעות הזו: 'אני יכול לראות ספר רק כשהוא פתוח.",
                "ענה עליה מתוך מקטע הספר שמופיע למטה")]
    public async Task WithABookId_TheRefusalAndTheGroundingRule_AreNeverBothInThePayload(
        string question, string refusalFragment, string groundingFragment)
    {
        var (service, provider) = ChatOverTheRealRouter(BookReader(Status()));

        await service.AnswerAsync(
            new ProductChatRequest(question, BookId: Guid.NewGuid()), CancellationToken.None);

        var payload = provider.Captured!.SystemMessage + "\n" + provider.Captured.Instruction;

        Assert.DoesNotContain(refusalFragment, payload, StringComparison.Ordinal);
        Assert.Contains(groundingFragment, payload, StringComparison.Ordinal);

        // VACUITY GUARD: the refusal fragment IS reachable on this exact code path, so its absence above
        // is the swap and not a fragment that never appears in any composed payload.
        var (bookless, booklessProvider) = ChatOverTheRealRouter();
        await bookless.AnswerAsync(new ProductChatRequest(question), CancellationToken.None);
        Assert.Contains(
            refusalFragment,
            booklessProvider.Captured!.SystemMessage + "\n" + booklessProvider.Captured.Instruction,
            StringComparison.Ordinal);
    }

    /// <summary>
    /// The instruction opens with the exact system message the provider was handed, with and without a
    /// book, in both languages. The rule is restated at the head of the user message because Ollama
    /// truncates from the start, so the two copies are not redundant, and must never be two different rules.
    /// </summary>
    [Theory]
    [InlineData("How do I export my book?", false)]
    [InlineData("איך מייצאים את הספר שלי?", false)]
    [InlineData("What happens to Miriam in chapter 4?", true)]
    [InlineData("מה קורה למרים בפרק 4?", true)]
    public async Task TheInstruction_OpensWithTheExactSystemMessage_TheProviderWasHanded(
        string question, bool withBook)
    {
        var (service, provider) = ChatOverTheRealRouter(withBook ? BookReader(Status()) : null);

        await service.AnswerAsync(
            new ProductChatRequest(question, BookId: withBook ? Guid.NewGuid() : (Guid?)null),
            CancellationToken.None);

        Assert.StartsWith(provider.Captured!.SystemMessage, provider.Captured.Instruction, StringComparison.Ordinal);
    }

    /// <summary>
    /// When one chapter number names two chapters of the book, the selector's recorded ambiguity reaches
    /// the provider's instruction as a note. Asserted on what the provider is handed, not on the composer,
    /// because what the composer produces and what the provider receives can differ.
    /// </summary>
    /// <remarks>The expected note is per question: its text is in the answer's language, which
    /// <c>ChatLanguage.Detect</c> picks from the question inside the service.</remarks>
    [Theory]
    [InlineData("What happens in chapter 5?",
        "Note: 2 chapters of this book are named chapter 5, and the briefs below cover 2 of them " +
        "(chapters 5 and 6); answer from those, say which chapters you are describing and that other " +
        "chapters share the name, and offer to narrow to one.")]
    [InlineData("מה קורה בפרק 5?",
        "Note: 2 פרקים בספר הזה נקראים פרק 5, והתקצירים שלמטה מכסים 2 מהם (פרקים 5 ו-6); ענה מתוכם, " +
        "אמור על אילו פרקים אתה מדבר ושיש בספר פרקים נוספים באותו שם, והצע לצמצם לפרק אחד.")]
    public async Task WithAnAmbiguousChapterNumber_TheNote_ReachesTheProvidersInstruction(
        string question, string expectedNote)
    {
        var keys = new BookArtifactSelector.BookQuestionKeys(
            new[] { 4, 5 }, Array.Empty<string>(), Array.Empty<string>(), true, new[] { 4, 5 })
        {
            AmbiguousChapterNumbers = new[]
            {
                new BookArtifactSelector.ChapterReferenceAmbiguity("chapter 5", new[] { 4, 5 }, 5)
            }
        };

        var blocks = new[]
        {
            Status(),
            new BookArtifactBlock(BookArtifactKind.ChapterText, new[] { "chapter-text:4" },
                                  "=== ARTIFACT ref=chapter-text:4 ===\nfour", 1),
            new BookArtifactBlock(BookArtifactKind.ChapterText, new[] { "chapter-text:5" },
                                  "=== ARTIFACT ref=chapter-text:5 ===\nfive", 1)
        };

        var (service, provider) = ChatOverTheRealRouter(BookReader(keys, blocks));
        await service.AnswerAsync(
            new ProductChatRequest(question, BookId: Guid.NewGuid()), CancellationToken.None);

        Assert.Contains(expectedNote, provider.Captured!.Instruction, StringComparison.Ordinal);

        // VACUITY GUARD: the same turn with NO recorded ambiguity carries no note, so an unambiguous
        // chapter question is unchanged and does not acquire a hedge.
        var (plain, plainProvider) = ChatOverTheRealRouter(BookReader(blocks));
        await plain.AnswerAsync(
            new ProductChatRequest(question, BookId: Guid.NewGuid()), CancellationToken.None);

        Assert.DoesNotContain("Note: ", plainProvider.Captured!.Instruction, StringComparison.Ordinal);
    }

    /// <summary>
    /// With routing on, as <c>appsettings.json</c> ships <c>ProductChat:RoutingEnabled</c>, a book question
    /// reaches the provider as the routed book message, literally. The tests above use the inert posture
    /// their byte-identity fences need; this one covers the path a deployment takes.
    ///
    /// <para>The expected literals are <c>ProductChatRoutePartitionTests</c>' hand-typed ones, shared rather
    /// than copied again: this file forbids regenerating a pin from the composer, not sharing one.</para>
    /// </summary>
    [Theory]
    [InlineData("What happens to Miriam in chapter 4?", ProductChatRoutePartitionTests.BookRouteEn)]
    [InlineData("מה קורה למרים בפרק 4?", ProductChatRoutePartitionTests.BookRouteHe)]
    public async Task WithRoutingOn_ABookQuestion_ReachesTheProviderAsTheHedgedBookMessage(
        string question, string expected)
    {
        var (service, provider) = ChatOverTheRealRouter(BookReader(Status()), routingEnabled: true);

        await service.AnswerAsync(
            new ProductChatRequest(question, BookId: Guid.NewGuid()), CancellationToken.None);

        Assert.NotNull(provider.Captured);
        Assert.Equal(expected, provider.Captured!.SystemMessage);

        // And the instruction still OPENS with the very string the provider was handed: the route is
        // applied to both copies of the rule or to neither.
        Assert.StartsWith(
            provider.Captured.SystemMessage, provider.Captured.Instruction, StringComparison.Ordinal);
    }

    /// <summary>
    /// With routing on, the briefs narration is absent from what the provider receives and the ban on
    /// asserting absence is still there. Checked over the whole payload, system slot plus instruction,
    /// because the rule is stated twice and removing it from one copy leaves the other saying the opposite.
    /// </summary>
    [Theory]
    [InlineData("What happens to Miriam in chapter 4?", "say that the briefs do not mention it",
                "never say that it does not happen in the book")]
    [InlineData("מה קורה למרים בפרק 4?", "אמור שהתקצירים אינם מזכירים",
                "לעולם אל תאמר שזה אינו קורה בספר")]
    public async Task WithRoutingOn_TheBriefsNarration_IsNotInThePayload_AndTheAbsenceBanStillIs(
        string question, string narration, string absenceBan)
    {
        var (service, provider) = ChatOverTheRealRouter(BookReader(Status()), routingEnabled: true);

        await service.AnswerAsync(
            new ProductChatRequest(question, BookId: Guid.NewGuid()), CancellationToken.None);

        var payload = provider.Captured!.SystemMessage + "\n" + provider.Captured.Instruction;

        Assert.DoesNotContain(narration, payload, StringComparison.Ordinal);
        Assert.Contains(absenceBan, payload, StringComparison.Ordinal);

        // VACUITY GUARD: the narration IS reachable on this exact code path with the flag off, so its
        // absence above is the routing and not a fragment that appears in no composed payload.
        var (union, unionProvider) = ChatOverTheRealRouter(BookReader(Status()), routingEnabled: false);
        await union.AnswerAsync(
            new ProductChatRequest(question, BookId: Guid.NewGuid()), CancellationToken.None);

        Assert.Contains(
            narration,
            unionProvider.Captured!.SystemMessage + "\n" + unionProvider.Captured.Instruction,
            StringComparison.Ordinal);
    }

    /// <summary>
    /// A null <c>AiRequest.SystemMessageOverride</c> leaves the factory's system message unchanged.
    /// Asserted over every <see cref="AiTaskType"/> value, not only product chat's, so a task type added
    /// later is covered without a new test.
    /// </summary>
    [Theory]
    [InlineData("he")]
    [InlineData("en")]
    public async Task ANullOverride_LeavesEveryTaskTypesSystemMessage_ExactlyAsTheFactoryBuiltIt(string language)
    {
        var factory = new PromptFactory();
        var provider = new CapturingProvider();
        var router = new AiRouter(
            Options.Create(new AiOptions { DefaultProvider = "Fake", DefaultModel = "m" }),
            factory,
            new Dictionary<string, IAiAnalysisProvider> { ["Fake"] = provider });

        var taskTypes = Enum.GetValues<AiTaskType>();
        Assert.NotEmpty(taskTypes);   // VACUITY GUARD: the loop below has something to iterate

        foreach (var taskType in taskTypes)
        {
            await router.CompleteAsync(new AiRequest
            {
                InputText = "text", Instruction = "instruction", TaskType = taskType, Language = language
            });

            var (expected, _) = factory.GetPrompt(taskType, language);
            Assert.Equal(expected, provider.Captured!.SystemMessage);
        }
    }

    /// <summary>
    /// A set override wins for every task type. Without this, the null-override test above would also pass
    /// against a router that ignored the property.
    /// </summary>
    [Fact]
    public async Task ASetOverride_ReplacesTheFactorysSystemMessage_ForEveryTaskType()
    {
        const string sentinel = "SYSTEM MESSAGE SUPPLIED BY THE CALLER";

        var factory = new PromptFactory();
        var provider = new CapturingProvider();
        var router = new AiRouter(
            Options.Create(new AiOptions { DefaultProvider = "Fake", DefaultModel = "m" }),
            factory,
            new Dictionary<string, IAiAnalysisProvider> { ["Fake"] = provider });

        foreach (var taskType in Enum.GetValues<AiTaskType>())
        {
            await router.CompleteAsync(new AiRequest
            {
                InputText = "text", Instruction = "instruction", TaskType = taskType, Language = "he",
                SystemMessageOverride = sentinel
            });

            Assert.Equal(sentinel, provider.Captured!.SystemMessage);
        }
    }

    /// <summary>
    /// Pins the roster of files under the API's <c>Services</c> that assign the override. A second caller
    /// setting it from a hand-composed string would give the grounding wording a second home, so adding
    /// one must be a deliberate change with this test to update.
    /// </summary>
    [Fact]
    public void OnlyProductChatService_SetsTheSystemMessageOverride()
    {
        var servicesRoot = System.IO.Path.Combine(ApiProjectDirectory(), "Services");
        Assert.True(System.IO.Directory.Exists(servicesRoot), $"expected the API's Services directory at {servicesRoot}");

        var setters = System.IO.Directory
            .EnumerateFiles(servicesRoot, "*.cs", System.IO.SearchOption.AllDirectories)
            .Where(path => System.IO.File.ReadAllText(path).Contains("SystemMessageOverride =", StringComparison.Ordinal))
            .Select(path => System.IO.Path.GetFileName(path))
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToList();

        Assert.Equal(new[] { "ProductChatService.cs" }, setters);
    }

    /// <summary>
    /// The API project directory, anchored on the SHIPPED guides directory
    /// (<c>&lt;api&gt;/Content/guides</c>) that <c>ProductChatCorpusTests.RealGuidesDirectory</c> already
    /// locates. Anchoring on a known file rather than on a directory NAME matters: the build output also
    /// contains a folder called <c>Pagedraft.Api</c>, so a name walk finds the copy in <c>bin</c>.
    /// </summary>
    private static string ApiProjectDirectory()
        => System.IO.Directory.GetParent(ProductChatCorpusTests.RealGuidesDirectory())!.Parent!.FullName;
}
