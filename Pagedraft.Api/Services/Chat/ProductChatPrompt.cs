using System.Text;

namespace Pagedraft.Api.Services.Chat;

/// <summary>
/// Pure prompt composition for the product chat: the grounding contract, the book-specific refusal and
/// the language rule. The text lives in <see cref="ProductChatPromptBlocks"/> (read it for why each
/// sentence is worded as it is); this class decides which sentences a route assembles.
///
/// <para>The rule is stated twice. <see cref="SystemMessage(string, bool)"/> is what
/// <c>PromptFactory.GetPrompt(AiTaskType.ProductChat, ...)</c> returns for the provider's system slot;
/// <see cref="ComposeInstruction"/> restates it at the head of the user message, above the guide text it
/// governs. The local provider concatenates system, instruction and input into one prompt and Ollama
/// truncates from the START on overrun, so a rule only in the system slot is the first thing lost.</para>
///
/// <para>The persona sentence (the assistant is named Show) is REGISTER ONLY: first person, warm, brief,
/// opening from what was asked; it states and scopes no rule. Do not add a request for varied openings
/// (it pushes on the question shape where fabrications lived) or a preference for paraphrase over quoting
/// a guide (clean pivots are verbatim guide lines). Friendliness comes from voice, never from facts.</para>
///
/// <para>No em-dash in any string here: they reach the user, and the model echoes its frame's punctuation.</para>
/// </summary>
public static class ProductChatPrompt
{
    // Section markers. ASCII and language-independent so a test can assert on them.

    /// <summary>
    /// The product-corpus section marker. It names the SUBJECT, not the source: a document-class noun in
    /// the data envelope (this marker, the per-document headers) is where the noun product answers narrate
    /// with comes from, and deleting the noun from the instructions alone only moved the narration onto
    /// the next noun. "PageDraft" is what the answer is already about, so repeating it is the topic, not
    /// a report on where the assistant looked.
    ///
    /// <para>Do not reword <see cref="ProductChatPromptBlocks.LanguageEn"/> for narration: the General route
    /// composes the same sentence and does not narrate. <see cref="BookMarker"/> and its
    /// <c>=== ARTIFACT ref=... ===</c> headers stay as they are: the book cell does not narrate. The
    /// measurements are in <c>docs/PRODUCT_CHAT_PROMPT_ATTEMPTS.md</c>.</para>
    /// </summary>
    internal const string GuidesMarker = "[PAGEDRAFT]";
    internal const string BookMarker = "[BOOK]";

    /// <summary>
    /// The per-document header: the <c>id</c> the citation line is built from, and NO document class (see
    /// <see cref="GuidesMarker"/>). The id is load-bearing: <see cref="ProductChatCitations"/> parses ids
    /// from the model's own closing line, never from this prompt, so an id reaches the reader's chips only
    /// by the model copying it from here. Without <c>id=</c> every chip silently degrades to the fall-back
    /// "everything this turn was given". <c>ProductChatCitationEnvelopeTests</c> pins the round trip.
    /// </summary>
    internal const string GuideHeaderPrefix = "=== id=";

    /// <summary>
    /// Says the title is the BOOK'S. The BOOK section's other titles are chapter titles (the
    /// <c>ChapterText</c> heading and the brief's "## Chapter N: title"), and with a bare title an answer
    /// named the open chapter by the book's title. The parenthesis is the load-bearing half: "Book title:"
    /// alone sits above a chapter title with nothing contrasting them. It does not close the class: a
    /// deictic question can still get the book's title as the chapter's (see
    /// <c>docs/PRODUCT_CHAT_PROMPT_ATTEMPTS.md</c>).
    ///
    /// <para>Not shaped like <c>=== ARTIFACT ref=... ===</c>: it has no ref, and a header advertising a ref
    /// the parser rejects gets written out verbatim by the model. English because nothing instructs the
    /// model to say it, unlike the section's note and <c>BookArtifactBlocks.AuthorFacingChapterName</c>,
    /// which are user-facing and in the answer's language.</para>
    /// </summary>
    internal const string BookTitleLabel = "Book title (not a chapter title): ";
    internal const string HistoryMarker = "[CONVERSATION]";
    internal const string QuestionMarker = "[QUESTION]";

    /// <summary>
    /// The system message for <c>AiTaskType.ProductChat</c>: the <see cref="ChatRoute.Union"/> composition,
    /// with the book refusal when <paramref name="bookAware"/> is false. <c>PromptFactory</c> returns this
    /// rather than keeping a second copy, so the grounding wording has one owner. The suite's byte-literal
    /// pins call this overload; keep it rather than migrating them to the route overload.
    /// </summary>
    public static string SystemMessage(string language, bool bookAware = false)
        => SystemMessage(language, ChatRoute.Union, bookAware);

    /// <summary>
    /// The system message for one <see cref="ChatRoute"/>. The route decides which sentence groups ride;
    /// <paramref name="bookAware"/> says whether a BOOK section SURVIVED the budget trim for a book rule to
    /// govern (see <c>ProductChatBudget.Composition.SystemMessage</c>).
    /// <list type="bullet">
    ///   <item><see cref="ChatRoute.Union"/>, the fallback every misroute lands on: the book grounding when
    ///     book blocks survived, the book refusal when they did not.</item>
    ///   <item><see cref="ChatRoute.Product"/>: the guides-only contract without source narration
    ///     (<c>ProductGroundingScoped</c>) and no book sentence; the deterministic path in
    ///     <c>ProductChatService</c> answers a book question with no book open.</item>
    ///   <item><see cref="ChatRoute.Book"/>: a one-sentence product rule plus the book rule with its briefs
    ///     fence hedged (<c>BookGroundingRouted</c>), only when a book section survived. Otherwise it falls
    ///     back to the Product arm, not Union's, whose refusal would be false on a turn that carried a bookId.</item>
    ///   <item><see cref="ChatRoute.General"/>: persona, the general block and the language rule. No
    ///     citation sentence: an answer from Show's own knowledge has no guide to name.</item>
    /// </list>
    /// <see cref="ComposeInstruction"/> restates this message by calling this method, so the two surfaces
    /// cannot drift. <c>ProductChatRoutePartitionTests</c> pins each route against hand-typed literals.
    /// </summary>
    /// <param name="guidesCarried">
    /// Whether any guide document rides in this turn's prompt; the citation sentence rides exactly when
    /// something citable does. False drops it from the Product arm: asking a turn with no ids to name the
    /// ids it used invites an invented one. Only a withheld English Product turn (a positive
    /// <see cref="ProductChatRouter.EnglishProductDocumentsFloor"/>, which ships at 0) reaches false there.
    /// </param>
    public static string SystemMessage(
        string language, ChatRoute route, bool bookAware, bool guidesCarried = true)
    {
        var hebrew = ChatLanguage.IsHebrew(language);
        var languageRule = hebrew ? ProductChatPromptBlocks.LanguageHe : ProductChatPromptBlocks.LanguageEn;

        if (route == ChatRoute.Union)
        {
            var unionHead = hebrew
                ? ProductChatPromptBlocks.GroundingHeHead
                : ProductChatPromptBlocks.GroundingEnHead;
            var unionMiddle = bookAware
                ? (hebrew ? ProductChatPromptBlocks.BookGroundingHe : ProductChatPromptBlocks.BookGroundingEn)
                : (hebrew ? ProductChatPromptBlocks.BookRefusalHe : ProductChatPromptBlocks.BookRefusalEn);
            var unionCitation = bookAware
                ? (hebrew ? ProductChatPromptBlocks.CitationLineBookAwareHe : ProductChatPromptBlocks.CitationLineBookAwareEn)
                : (hebrew ? ProductChatPromptBlocks.CitationLineHe : ProductChatPromptBlocks.CitationLineEn);

            // UNION IGNORES guidesCarried. It is reached with no guides only through an empty selection,
            // which ProductChatService fail-safes on before composing, so a branch here would be dead code
            // and a second version of the fallback a misroute lands on.
            return unionHead + unionMiddle + unionCitation + languageRule;
        }

        var persona = hebrew ? ProductChatPromptBlocks.PersonaHe : ProductChatPromptBlocks.PersonaEn;

        if (route == ChatRoute.General)
        {
            var general = hebrew
                ? ProductChatPromptBlocks.GeneralGroundingHe
                : ProductChatPromptBlocks.GeneralGroundingEn;

            return persona + general + languageRule;
        }

        if (route == ChatRoute.Book && bookAware)
        {
            var productRule = hebrew
                ? ProductChatPromptBlocks.BookProductRuleHe
                : ProductChatPromptBlocks.BookProductRuleEn;
            var bookRule = hebrew
                ? ProductChatPromptBlocks.BookGroundingRoutedHe
                : ProductChatPromptBlocks.BookGroundingRoutedEn;
            var bookCitation = hebrew
                ? ProductChatPromptBlocks.CitationLineBookAwareHe
                : ProductChatPromptBlocks.CitationLineBookAwareEn;

            return persona + productRule + bookRule + bookCitation + languageRule;
        }

        // PRODUCT, and BOOK with nothing left to ground a book rule on. A Product turn whose guides were
        // withheld also lands here and keeps this contract, not General's: GeneralGrounding licenses an
        // answer from Show's own knowledge, which on a product question is an invented product behavior.
        // ProductGroundingScoped's anti-fabrication rules hold with nothing written below, which leaves
        // its refusal exemplar as the only move.
        var productGrounding = hebrew
            ? ProductChatPromptBlocks.ProductGroundingScopedHe
            : ProductChatPromptBlocks.ProductGroundingScopedEn;
        var citation = guidesCarried
            ? (hebrew ? ProductChatPromptBlocks.CitationLineHe : ProductChatPromptBlocks.CitationLineEn)
            : string.Empty;

        return persona + productGrounding + citation + languageRule;
    }

    /// <summary>
    /// Composes the complete user-message instruction: the whole <c>SystemMessage</c> (persona,
    /// grounding, language rule), then the selected guides WHOLE (each under a header naming its <c>id</c>
    /// and <c>lang</c>, so the model can cite an id rather than a title), then the book section when
    /// <paramref name="book"/> is not empty, then the capped conversation history.
    ///
    /// <para>The QUESTION is deliberately NOT part of this string: it travels as
    /// <c>AiRequest.InputText</c> and providers append it after the instruction, which puts it last in
    /// the prompt. The marker line for it is emitted here so the boundary is explicit.</para>
    /// </summary>
    /// <param name="history">
    /// Already capped by <c>ProductChatService</c>. Do not cap here too: a budget rule enforced in two
    /// places will disagree with itself.
    /// </param>
    /// <param name="book">
    /// The retrieved book artifacts, already ordered and trimmed by <see cref="ProductChatBudget"/>.
    /// EMPTY composes the book-less instruction: no <see cref="BookMarker"/>, no book-aware system
    /// message, no book context line.
    /// </param>
    /// <param name="bookTitle">
    /// A label so the assistant can name WHICH book it is looking at; the artifacts are the grounding.
    /// Rendered under <see cref="BookTitleLabel"/>, which says whose title it is.
    /// </param>
    /// <param name="bookNote">
    /// A short note on how the question resolved against the book
    /// (<see cref="BookArtifactBlocks.BookSectionNote"/>), present only when there is something to say.
    /// It arrives already in the answer's language and is user-facing by contract: the grounding clause,
    /// in both grounding strings, tells the model to act on it and relay its facts. Null or blank emits
    /// nothing, so an ordinary chapter answer gains no hedge.
    /// </param>
    /// <param name="route">
    /// The resolved <see cref="ChatRoute"/>, defaulted to <see cref="ChatRoute.Union"/>. Threaded, not
    /// re-derived: the head of this instruction and the request's system slot must be the SAME string
    /// (see <c>ProductChatBudget.Composition.SystemMessage</c>).
    /// </param>
    public static string ComposeInstruction(
        string language,
        IReadOnlyList<GuideDocument> guides,
        IReadOnlyList<ProductChatTurn> history,
        IReadOnlyList<BookArtifactBlock>? book = null,
        string? bookTitle = null,
        string? bookNote = null,
        ChatRoute route = ChatRoute.Union)
    {
        var isHebrew = ChatLanguage.IsHebrew(language);
        var bookBlocks = book ?? Array.Empty<BookArtifactBlock>();
        var sb = new StringBuilder();

        // guidesCarried IS DERIVED FROM THE LIST THIS METHOD RENDERS, never passed in, so the rule at the
        // head and the section under it cannot disagree about whether there are documents.
        // ProductChatBudget derives the system slot's value from the same trimmed list.
        sb.Append(SystemMessage(
              language, route, bookAware: bookBlocks.Count > 0, guidesCarried: guides.Count > 0))
          .Append("\n\n");

        // THE MARKER RIDES ONLY WHEN THERE IS SOMETHING UNDER IT. An empty section is worse than none: it
        // is a labelled place where the answer's grounding is supposed to be.
        if (guides.Count > 0)
        {
            sb.Append(GuidesMarker).Append('\n');
            foreach (var guide in guides)
            {
                sb.Append(GuideHeaderPrefix).Append(guide.Id)
                  .Append(" lang=").Append(guide.Lang)
                  .Append(" ===\n")
                  .Append(guide.Body)
                  .Append("\n\n");
            }
        }

        if (bookBlocks.Count > 0)
        {
            sb.Append(BookMarker).Append('\n');
            if (!string.IsNullOrWhiteSpace(bookTitle))
                sb.Append(BookTitleLabel).Append(bookTitle!.Trim()).Append('\n');

            if (!string.IsNullOrWhiteSpace(bookNote))
                sb.Append("Note: ").Append(bookNote!.Trim()).Append('\n');

            foreach (var block in bookBlocks)
            {
                sb.Append(block.Text).Append("\n\n");
            }
        }

        if (history.Count > 0)
        {
            sb.Append(HistoryMarker).Append('\n');
            foreach (var turn in history)
            {
                sb.Append(turn.IsUser
                        ? (isHebrew ? "משתמש: " : "user: ")
                        : (isHebrew ? "עוזר: " : "assistant: "))
                  .Append(turn.Content)
                  .Append('\n');
            }

            sb.Append('\n');
        }

        sb.Append(QuestionMarker);
        return sb.ToString();
    }
}

/// <summary>
/// One prior conversation turn as the server forwards it. The client sends the part of the transcript
/// it wants carried, and the server caps it (see <c>ProductChatService.MaxHistoryTurns</c>).
/// </summary>
public sealed record ProductChatTurn(bool IsUser, string Content);
