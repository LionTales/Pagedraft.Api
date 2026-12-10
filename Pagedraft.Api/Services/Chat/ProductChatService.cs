using Microsoft.Extensions.Options;
using Pagedraft.Api.Models.Dtos;
using Pagedraft.Api.Services.Ai;
using Pagedraft.Api.Services.Ai.Contracts;
using Pagedraft.Api.Services.Analysis;

namespace Pagedraft.Api.Services.Chat;

/// <summary>
/// Grounded product Q&amp;A over the shipped guides corpus, with citations.
///
/// <para>ROUTING is through <see cref="IAiRouter"/> with <see cref="AiTaskType.ProductChat"/> and
/// nothing else, never a provider directly, so this feature can move from local Ollama to cloud by
/// config and its tuning cannot be moved by a change made for chapter QA. It does NOT call
/// <c>BookAiTierResolver</c>: <c>ProductChat</c> is outside <c>AiTierPolicy.TieredTasks</c>, so it
/// always runs on the Fast (local) rung.</para>
///
/// <para>FAIL-SAFE, AND OBSERVABLE. A missing, unreadable or empty corpus, a router that throws and an
/// empty completion each produce an honest fixed sentence with <c>isGrounded=false</c> and a
/// machine-readable fault reason, never an answer from the model's priors, and each LOGS its cause. The
/// question TEXT is never logged; lengths, counts, ids and reasons are.</para>
///
/// <para>The em-dash, forbidden in user-facing text, is rewritten on the way out
/// (<see cref="ProductChatPunctuation"/>), AFTER the citation parse, and the rewrite LOGS its count: a
/// silent rewrite of model output ships its failures invisibly.</para>
/// </summary>
public class ProductChatService
{
    /// <summary>
    /// How many prior turns are forwarded to the model, newest kept. The client is NOT trusted to bound
    /// its history: the context-budget math assumes a bounded history and does not by itself protect the
    /// window on a long conversation, and an unbounded list would overrun the 16k window silently rather
    /// than fail.
    /// </summary>
    public const int MaxHistoryTurns = 8;

    /// <summary>
    /// Per-turn character cap. The turn COUNT alone does not bound the history: one pasted turn can
    /// be larger than the whole guides corpus. Sized so eight capped turns cost roughly 4k Hebrew
    /// tokens at a ~2 chars/token floor, which the Hebrew worst-case retrieval budget absorbs.
    ///
    /// <para>These two caps SHAPE the history; they do not BOUND the prompt. Both are proxies, and
    /// neither can see the other half of the prompt (the guides, which grow whenever the corpus is
    /// edited). The real bound is <see cref="ProductChatBudget"/>, measured on what is actually
    /// composed.</para>
    /// </summary>
    public const int MaxHistoryTurnChars = 1000;

    // Fail-safe copy. No em-dash: these strings are rendered to the user.

    private const string GuidesUnreachableHe =
        "אינני מצליח להגיע כרגע למדריכים של PageDraft, ולכן לא אענה מתוך ניחוש. נסו שוב בעוד רגע.";

    private const string GuidesUnreachableEn =
        "I cannot reach the PageDraft guides right now, so I will not answer from guesswork. " +
        "Please try again in a moment.";

    private const string AnswerUnavailableHe =
        "המדריכים זמינים, אבל לא הצלחתי להפיק תשובה כרגע. נסו שוב בעוד רגע.";

    private const string AnswerUnavailableEn =
        "The guides are available, but I could not produce an answer right now. Please try again in a moment.";

    /// <summary>
    /// How many guides ride along when a bookId IS present; a book-less request keeps the default of 4.
    /// Token arithmetic, not a measurement (see <c>docs/PRODUCT_CHAT_PROMPT_ATTEMPTS.md</c>): the Hebrew
    /// worst case leaves no room for book artifacts on top of the full guide set, so halving the guides
    /// frees it before the reactive trimmer has to. The floor stays
    /// <see cref="ProductChatBudget.MinGuides"/>, so a mixed question never loses ALL product grounding.
    /// </summary>
    public const int BookAwareGuideCount = 2;

    /// <summary>
    /// How many guides ride along on <see cref="ChatRoute.Book"/>. The answer comes out of the BOOK
    /// section, so a guide is there only for the one sentence that still points at the guides; one keeps it
    /// honest, and it equals <see cref="ProductChatBudget.MinGuides"/>, so the trimmer never cuts below it.
    /// The tokens go to book artifacts. Applied by trimming the best-first SCORED selection (the router
    /// thresholds its top score, so it runs before the route), whose head is what selecting one would return.
    /// </summary>
    public const int BookRouteGuideCount = 1;

    /// <summary>
    /// How many guides ride along on <see cref="ChatRoute.General"/>: NONE. Handed product prose, a craft
    /// answer improvises product behavior no guide mentions, and the route is reached only with a craft
    /// signal and no product, book or open-book signal, so no guide was going to answer it.
    ///
    /// <para>Below <see cref="ProductChatBudget.MinGuides"/> on purpose: that is the budget TRIMMER's
    /// floor, and this is the route deciding the turn's grounding before composition, as
    /// <see cref="BookRouteGuideCount"/> does. The trimmer never sees a selection below its floor.</para>
    /// </summary>
    public const int GeneralRouteGuideCount = 0;

    // The deterministic answer for a book question with no book open. Code, not a prompt sentence: a
    // fixed string cannot drift with the model's compliance and costs no round trip.
    // ProductChatPromptBlocks.BookRefusalHe/En quote these word for word, so a change to either string is
    // a change to that block too. No em-dash: these strings are rendered to the user.

    private const string OpenTheBookHe =
        "אני יכול לראות ספר רק כשהוא פתוח. פתחו את הספר שעליו אתם שואלים ושאלו אותי שוב, ואסתכל בו.";

    private const string OpenTheBookEn =
        "I can only see a book while it is open. Open the book you are asking about and ask me again, " +
        "and I will look at it.";

    private const string BookUnreachableHe =
        "אינני מצליח לראות כרגע את הספר שלכם, ולכן לא אענה עליו מתוך ניחוש. נסו שוב בעוד רגע.";

    private const string BookUnreachableEn =
        "I cannot see your book right now, so I will not answer about it from guesswork. " +
        "Please try again in a moment.";

    private readonly GuidesCorpusReader _guides;
    private readonly IAiRouter _router;
    private readonly IOptions<AiOptions> _aiOptions;
    private readonly IBookChatContextReader _bookContext;
    private readonly ILogger<ProductChatService> _logger;
    private readonly ProductChatGroundingCapture? _capture;
    private readonly IOptions<ProductChatOptions>? _productChatOptions;

    /// <param name="productChatOptions">
    /// The routing flag. Optional, like <paramref name="capture"/>, because the composed-prompt pin tests
    /// construct this service directly and must not need editing. NULL MEANS ROUTING OFF, which is also
    /// the class default of <see cref="ProductChatOptions.RoutingEnabled"/>.
    /// </param>
    /// <param name="capture">
    /// The per-request grounding scratchpad, optional for the same reason. Null means nobody is recording
    /// this turn. It NEVER affects what is composed or answered.
    /// </param>
    public ProductChatService(
        GuidesCorpusReader guides,
        IAiRouter router,
        IOptions<AiOptions> aiOptions,
        IBookChatContextReader bookContext,
        ILogger<ProductChatService> logger,
        ProductChatGroundingCapture? capture = null,
        IOptions<ProductChatOptions>? productChatOptions = null)
    {
        _guides = guides;
        _router = router;
        _aiOptions = aiOptions;
        _bookContext = bookContext;
        _logger = logger;
        _capture = capture;
        _productChatOptions = productChatOptions;
    }

    /// <summary>
    /// Answers one product question. Never throws for a reachable-but-broken dependency; the caller
    /// gets a <see cref="ProductChatResponseDto"/> whose <c>IsGrounded</c> says which kind of answer
    /// it is. Cancellation IS propagated, because a cancelled request has no user left to mislead.
    /// </summary>
    public async Task<ProductChatResponseDto> AnswerAsync(ProductChatRequest request, CancellationToken ct)
    {
        var question = (request.Question ?? string.Empty).Trim();
        var language = ChatLanguage.Detect(question, request.Language);

        var corpus = _guides.Load();
        if (!corpus.CanGround)
        {
            var fault = corpus.Fault ?? ProductChatFaults.GuidesEmpty;
            _logger.LogWarning(
                "Product chat REFUSED to ground an answer ({Fault}): the guides corpus at {GuidesDirectory} " +
                "yielded {DocumentCount} usable guide(s) ({UnparseableCount} rejected). Answering from the " +
                "model's own knowledge is exactly the failure this refusal exists to prevent, so the caller " +
                "gets the honest fail-safe instead.",
                fault, corpus.ResolvedDirectory, corpus.Documents.Count, corpus.UnparseableFileCount);
            return FailSafe(language, fault);
        }

        // SCORED, so the router can threshold the top score the ranking ALREADY computed rather than
        // ranking the corpus a second time with a copy of the weights. Select() itself delegates
        // to SelectScored, so there is one ordering and the two cannot disagree.
        var scored = GuideSelector.SelectScored(
            question, corpus.Documents, language,
            request.BookId.HasValue ? BookAwareGuideCount : GuideSelector.DefaultCount);
        IReadOnlyList<GuideDocument> selected = scored.Select(s => s.Document).ToList();
        if (selected.Count == 0)
        {
            // Unreachable while the corpus is non-empty (the selector never refuses on a weak match),
            // stated rather than assumed so a future selector change cannot silently ground nothing.
            _logger.LogWarning(
                "Product chat REFUSED to ground an answer ({Fault}): the selector returned no guide from a " +
                "corpus of {DocumentCount}. This should be unreachable; the selector is contracted to return " +
                "its top N whenever the corpus is non-empty.",
                ProductChatFaults.GuidesEmpty, corpus.Documents.Count);
            return FailSafe(language, ProductChatFaults.GuidesEmpty);
        }

        var receivedTurns = request.History?.Count ?? 0;
        var history = CapHistory(request.History);

        // THE ROUTE IS RESOLVED ALWAYS AND APPLIED ONLY BEHIND THE FLAG. Resolving is a pure string scan,
        // and a route nobody can see is a route nobody can calibrate. With the flag off the prompt is forced
        // to Union. The flag rolls back every ROUTING decision, not the book refusal's wording: nothing
        // should re-introduce a prompt that says the book feature is coming.
        var routingEnabled = _productChatOptions?.Value.RoutingEnabled ?? false;
        var guideTopScore = GuideSelector.TopScore(scored);
        var resolvedRoute = ProductChatRouter.Resolve(
            question, request.BookId.HasValue, language, guideTopScore);
        var route = routingEnabled ? resolvedRoute : ChatRoute.Union;

        // A BOOK QUESTION WITH NO BOOK OPEN IS ANSWERED HERE, IN CODE, before any model call: there is
        // nothing to compose an answer from. Like the fail-safes, "never from priors" and "never claim the
        // feature is coming" are properties of the code path, not of the model's compliance.
        if (routingEnabled
            && ProductChatRouter.AsksAboutABookThatIsNotOpen(question, request.BookId.HasValue, guideTopScore))
        {
            _logger.LogInformation(
                "Product chat answered DETERMINISTICALLY in {Language}: the question names a place inside a " +
                "manuscript and the request carried no bookId, so there is nothing to ground an answer in " +
                "and no model was called. Question {QuestionChars} chars, guide top score {GuideTopScore}. " +
                "The route the router would have resolved was {ResolvedRoute}.",
                language, question.Length, guideTopScore, resolvedRoute);

            // IsGrounded TRUE and FaultReason NULL: this is an ANSWER. The client renders a fault with its
            // own per-reason copy and discards the server's prose (product-chat.component.ts,
            // acceptResponse), so as a fault this sentence would never reach the author.
            return new ProductChatResponseDto(
                ChatLanguage.IsHebrew(language) ? OpenTheBookHe : OpenTheBookEn,
                Array.Empty<string>(), language, IsGrounded: true, FaultReason: null,
                ArtifactRefs: Array.Empty<string>(), BookFaultReason: null);
        }

        // AN ENGLISH PRODUCT TURN UNDER THE DOCUMENTS FLOOR IS HANDED NO DOCUMENTS. Off as shipped: the
        // floor is 0 in appsettings.json and in the ProductChatOptions class default (0 or less is the kill
        // switch), so this never fires. Read ProductChatRouter.EnglishProductDocumentsFloor BEFORE raising
        // it: the measured lever produced invented product behavior. Everything below still handles a
        // positive floor.
        var documentsFloor = _productChatOptions?.Value.EnglishProductDocumentsFloor
                             ?? ProductChatRouter.EnglishProductDocumentsFloor;
        var withholdDocuments = ProductChatRouter.WithholdsProductDocuments(
            route, language, guideTopScore, documentsFloor);

        // THE ROUTE DECIDES HOW MANY GUIDES THE TURN HAS, trimmed from the SCORED selection (it had to run
        // first for the router's threshold). See BookRouteGuideCount and GeneralRouteGuideCount.
        var routeGuideCount = route switch
        {
            ChatRoute.Book => BookRouteGuideCount,
            ChatRoute.General => GeneralRouteGuideCount,
            // General's count, reused: a withheld turn gets General's treatment of the documents, and a
            // second zero with its own name would be a second thing to keep in step.
            ChatRoute.Product when withholdDocuments => GeneralRouteGuideCount,
            _ => selected.Count,
        };

        if (selected.Count > routeGuideCount)
        {
            selected = selected.Take(routeGuideCount).ToList();
        }

        if (withholdDocuments)
        {
            // ITS OWN LINE, so a gate can attribute per record and the ROUTED line below keeps the shape the
            // gate harness parses. No question text.
            _logger.LogInformation(
                "Product chat WITHHELD the documents on this turn: {Language} {Route}, guide top score " +
                "{GuideTopScore} below the English product documents floor of {DocumentsFloor}. The model " +
                "gets the product grounding rule and no guide text and no citation sentence, so the only " +
                "answer available to it is the refusal that rule ends with. Guides dropped: {DroppedGuides}.",
                language, route, guideTopScore, documentsFloor, scored.Count);
        }

        // The BOOK half. Absent bookId = no read, no blocks, no prompt change. It runs in its OWN try, and a
        // failure here NEVER takes the guides half down. Product and General skip the read: their message
        // is book-less, so artifacts would be grounding with no rule above it.
        var book = BookChatContext.None;
        if (request.BookId.HasValue && RouteReadsTheBook(route))
        {
            // The ambient open chapter travels with the read and NOWHERE else: it is a retrieval input,
            // not a second book scope.
            var ambient = new AmbientChapterContext(request.AmbientChapterId, request.AmbientChapterOrder);

            book = await ReadBookContextAsync(request.BookId.Value, question, language, ambient, ct)
                .ConfigureAwait(false);

            if (book.IsBlind)
            {
                _logger.LogWarning(
                    "Product chat REFUSED to answer about book {BookId} ({Faults}): not one book artifact " +
                    "could be read, not even the statuses. Answering about a manuscript nothing was read " +
                    "from is exactly the failure this refusal exists to prevent, so the caller gets the " +
                    "honest fail-safe instead.",
                    request.BookId.Value, string.Join(", ", book.Faults));
                return BookFailSafe(language, book.Faults);
            }
        }

        // THE PROMPT IS BOUNDED HERE, not by the turn cap above. Ollama truncates from the START (the
        // grounding rule, the guides, the book artifacts), so an overrun returns a confident ungrounded
        // answer. History is dropped first, then book artifacts by priority, guides near the last resort;
        // the citation is computed against what SURVIVED.
        var composed = ProductChatBudget.Compose(
            language, selected, history, question, InputTokenBudget(), book.Blocks, book.BookTitle,
            book.Keys, route);
        var instruction = composed.Instruction;
        selected = composed.Guides;
        LogTrim(composed, history.Count);

        // Both the resolved and the applied route are logged: "what it would have done" is the only
        // calibration data while the flag is off. No question text.
        //
        // THE PREFIX OF THIS MESSAGE, UP TO AND INCLUDING THE SCORE, IS PARSED BY THE LIVE GATE HARNESS.
        // New facts go on the END (or on their own line); re-ordering the head silently empties the
        // harness's route columns.
        _logger.LogInformation(
            "Product chat ROUTED this turn to {ResolvedRoute} (applied: {AppliedRoute}; routing enabled: " +
            "{RoutingEnabled}). Language {Language}, bookId present: {HasBookId}, guide top score " +
            "{GuideTopScore} against a strong-match threshold of {StrongGuideTopScore}. Documents withheld: " +
            "{DocumentsWithheld} (English product documents floor {DocumentsFloor}). A route resolved " +
            "but not applied changed nothing about this answer: the turn composed Union either way.",
            resolvedRoute, route, routingEnabled, language, request.BookId.HasValue,
            guideTopScore, ProductChatRouter.StrongGuideTopScore, withholdDocuments, documentsFloor);

        AiResponse response;
        try
        {
            response = await _router.CompleteAsync(new AiRequest
            {
                InputText = question,
                Instruction = instruction,
                TaskType = AiTaskType.ProductChat,
                Language = language,
                SourceId = "product-chat",
                // THE SYSTEM SLOT CARRIES THE STRING THE INSTRUCTION OPENS WITH, taken from the composition.
                // PromptFactory sees only the task type and returns the book-less Union message, which on a
                // book-scoped turn would collide with the book rule in the instruction.
                SystemMessageOverride = composed.SystemMessage
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "Product chat could not reach the routed model for {Task}; returning the honest fail-safe " +
                "({Fault}) rather than an ungrounded answer. Guides selected: [{GuideIds}].",
                AiTaskType.ProductChat, ProductChatFaults.ModelUnavailable, string.Join(", ", Ids(selected)));
            return FailSafe(language, ProductChatFaults.ModelUnavailable);
        }

        if (string.IsNullOrWhiteSpace(response.Content))
        {
            _logger.LogWarning(
                "Product chat got an EMPTY completion from {Provider}/{Model} for {Task}; returning the " +
                "fail-safe ({Fault}). Guides selected: [{GuideIds}], instruction {InstructionChars} chars.",
                response.Provider, response.Model, AiTaskType.ProductChat, ProductChatFaults.EmptyAnswer,
                string.Join(", ", Ids(selected)), instruction.Length);
            return FailSafe(language, ProductChatFaults.EmptyAnswer);
        }

        // Citations are computed against what SURVIVED composition, so a trim never leaves a citation
        // pointing at dropped grounding. The General route and a withheld Product turn license NOTHING:
        // neither is asked for a citation line, and the parser's no-line fallback would otherwise chip
        // guides the answer never used. Keep the withheld arm explicit: an empty AcceptableReferences
        // agrees today only because Product never reads the book.
        var acceptable = route == ChatRoute.General || withholdDocuments
            ? Array.Empty<string>()
            : composed.AcceptableReferences;

        // ON THE PRODUCT ROUTE A REPLY THAT NAMES NOTHING CITES NOTHING: its grounding ends by telling the
        // model to refuse and stop, so naming no guide is an ordinary outcome, and the fallback would put
        // guide chips under the refusal. Book and Union keep the fallback (see ProductChatCitations).
        var onMiss = route == ChatRoute.Product
            ? ProductChatCitations.MissPolicy.CiteNothingWhenNothingIsNamed
            : ProductChatCitations.MissPolicy.FallBackToTheCarriedSet;

        var (answer, references) = ProductChatCitations.Extract(
            response.Content.Trim(), acceptable, onMiss);

        var guideIds = references.Where(r => !BookArtifactRefs.LooksLikeArtifactRef(r)).ToList();
        var artifactRefs = references.Where(BookArtifactRefs.LooksLikeArtifactRef).ToList();

        // THE INTERNAL-TOKEN STRIP RUNS AFTER THE CITATION PARSE, which owns the citation line, and BEFORE
        // THE PUNCTUATION REPAIR, because it only deletes. A token wrapped in backticks goes WITH its
        // wrapper on both the token and the whole-group path: a stray backtick flips the repair's code-span
        // parity (never reset at a newline) and silently stops its em-dash repair.
        // ProductChatInternalLabelStripTests pins both paths.
        var (stripped, internalLabels) = ProductChatInternalLabels.Strip(answer, out var keptInsteadOfEmptying);
        var strippedChars = answer.Length - stripped.Length;

        if (keptInsteadOfEmptying > 0)
        {
            // THE STRIP REFUSED (ProductChatInternalLabels DECISION 6): removing every internal token would
            // have emptied the answer, so they ship. A separate Warning, not folded into the count below: it
            // says the MODEL answered with nothing but scaffolding (a grounding question), and these emitted
            // tokens must still reach the emission rate.
            _logger.LogWarning(
                "Product chat KEPT {KeptInternalLabelCount} internal token(s) in the answer prose that it " +
                "would otherwise have removed: the strip would have emptied the answer, and an empty card " +
                "that claims to be grounded is worse than a leaked token. The answer was {AnswerChars} " +
                "chars and nothing else survived the strip. Answered in {Language} via {Provider}/{Model}. " +
                "This means the MODEL returned an answer made only of its own scaffolding, which is a " +
                "grounding question and not a rendering one.",
                keptInsteadOfEmptying, answer.Length, language, response.Provider, response.Model);
        }
        else if (internalLabels > 0)
        {
            // A silent rewrite of model output must log. This count and the kept count above are the only
            // place the model's emission rate stays visible: a gate scoring the returned answer scores the
            // POST-strip text.
            //
            // The character count rides beside the token count because one token can carry a whole
            // parenthetical away (bounded at ProductChatInternalLabels.MaxGroupChars). A length, never the text.
            _logger.LogWarning(
                "Product chat REMOVED {InternalLabelCount} internal token(s), {RemovedChars} of " +
                "{AnswerChars} chars, from the answer prose before returning it: bracketed chapter labels, " +
                "artifact refs or whole/EXCERPT glosses, none of which the author can act on and all of " +
                "which malform inside RTL prose. Answered in {Language} via {Provider}/{Model}. This is a " +
                "RENDERING guard, not a fix to what the model emits: a rate materially above the measured " +
                "~1 in 16 book-scoped answers wants a look at the grounding clause, but NOT a prohibition " +
                "naming the token, which this program has recorded failing three times.",
                internalLabels, strippedChars, answer.Length, language, response.Provider, response.Model);
        }
        else
        {
            // The DENOMINATOR for a leak rate: "ran and found nothing" must differ from "did not run".
            // Debug, because it fires on nearly every answer.
            _logger.LogDebug(
                "Product chat found NO internal tokens in the answer prose ({AnswerChars} chars); the strip " +
                "ran and changed nothing. Answered in {Language} via {Provider}/{Model}. This line is the " +
                "denominator: without it a clean answer and an answer this layer never saw look identical.",
                answer.Length, language, response.Provider, response.Model);
        }

        answer = stripped;

        // PUNCTUATION REPAIR RUNS AFTER THE CITATION PARSE, never before. The parser reads the answer's
        // LAST line, where the label sits on it, and the character immediately before that label (its
        // Guard A refuses a label glued to a letter or digit). Rewriting punctuation first would change
        // what it sees, so the repair only ever touches the prose the parser already handed back.
        var (repaired, emDashes) = ProductChatPunctuation.Repair(answer);
        if (emDashes > 0)
        {
            // A silent rewrite of model output that says nothing is a layer that ships its failures
            // invisibly. The COUNT is logged (never the answer text, same rule as the question): this
            // line is the only thing that would say so if a prompt or corpus change started producing
            // em-dashes materially above the rate the live runs measured.
            _logger.LogWarning(
                "Product chat REPAIRED the answer punctuation before returning it: replaced {EmDashCount} " +
                "em-dash(es) (U+2014) with a comma. Model output is user-facing text, so it is covered by the " +
                "no-em-dash rule that the authored strings already honour, but no authored-string discipline " +
                "reaches it. Answered in {Language} via {Provider}/{Model} from guides [{CitedGuideIds}]. " +
                "A rate materially above the measured ~5 in 108 wants a prompt or corpus look, not a wider rewrite.",
                emDashes, language, response.Provider, response.Model, string.Join(", ", guideIds));
        }

        answer = repaired;

        // NEVER AN EMPTY ANSWER FLAGGED AS GROUNDED. The emptiness check above runs on response.Content,
        // upstream of the three rewrite layers; this one checks what the author gets after all three, so a
        // change to any of them degrades to an honest refusal rather than a blank card. It is live coverage,
        // not only a fence: ProductChatPunctuation has no never-empty guard and drops an answer of a single
        // em-dash whole.
        if (string.IsNullOrWhiteSpace(answer))
        {
            _logger.LogError(
                "Product chat REWROTE THE ANSWER AWAY: the model returned {ModelChars} chars and the " +
                "citation, internal-token and punctuation layers between them left {FinalChars}. Returning " +
                "the fail-safe ({Fault}) rather than an empty answer flagged as grounded. This is a defect " +
                "in a rewrite layer, not a model failure. Read the layer counts on the lines above before " +
                "blaming the strip: only ProductChatInternalLabels carries a never-empty guard, so an " +
                "answer emptied with its removal count at zero was emptied by one of the other two. " +
                "Answered in " +
                "{Language} via {Provider}/{Model}.",
                response.Content.Length, answer.Length, ProductChatFaults.EmptyAnswer,
                language, response.Provider, response.Model);
            return FailSafe(language, ProductChatFaults.EmptyAnswer);
        }

        _logger.LogInformation(
            "Product chat answered in {Language} from guides [{CitedGuideIds}] (selected [{SelectedGuideIds}]) " +
            "and book artifacts [{CitedArtifactRefs}] (carried [{CarriedArtifactRefs}]) via {Provider}/{Model}. " +
            "Question {QuestionChars} chars, history {ForwardedTurns} of {ReceivedTurns} " +
            "turns forwarded, instruction {InstructionChars} chars, ~{EstimatedTokens} of {BudgetTokens} input tokens.",
            language, string.Join(", ", guideIds), string.Join(", ", Ids(selected)),
            string.Join(", ", artifactRefs),
            string.Join(", ", composed.BookBlocks.SelectMany(b => b.References)),
            response.Provider, response.Model, question.Length, composed.History.Count, receivedTurns,
            instruction.Length, composed.EstimatedTokens, composed.BudgetTokens);

        // The grounding snapshot takes the same values the log line above formats, so the two cannot drift.
        // Nothing reads it back here; a null capture makes this a no-op.
        _capture?.CaptureCitation(
            language, guideIds, Ids(selected), artifactRefs,
            composed.BookBlocks.SelectMany(b => b.References),
            response.Provider, response.Model,
            composed.History.Count, receivedTurns, instruction.Length,
            composed.EstimatedTokens, composed.BudgetTokens);

        return new ProductChatResponseDto(
            answer, guideIds, language, IsGrounded: true, FaultReason: null,
            ArtifactRefs: artifactRefs,
            BookFaultReason: book.Faults.Count > 0 ? book.Faults[0] : null,
            // FROM THE SELECTION, NEVER FROM THE ANSWER: nothing the model writes can set or clear it.
            // BookChatContext.None carries Keys.Empty, so this is false on every book-less turn.
            NeedsChapterClarification: book.Keys.NeedsChapterClarification);
    }

    /// <summary>
    /// Whether this route has a rule to govern book artifacts with. Only <see cref="ChatRoute.Book"/> and
    /// <see cref="ChatRoute.Union"/> compose a message that says what may be asserted from the BOOK
    /// section; reading artifacts for the other two would put grounding in the prompt with no contract
    /// above it.
    /// </summary>
    private static bool RouteReadsTheBook(ChatRoute route)
        => route is ChatRoute.Book or ChatRoute.Union;

    /// <summary>
    /// Retrieves the book half. The reader records typed faults for a broken SOURCE rather than throwing,
    /// so this catch is for the reader breaking its own contract, and it still logs.
    ///
    /// <para>A PARTIAL fault (the review status threw while the briefs read fine) leaves faults on the
    /// context and the turn proceeds with what survived: a thinner answer beats a refusal. Only
    /// <see cref="BookChatContext.IsBlind"/> earns the caller's <see cref="BookFailSafe"/>.</para>
    /// </summary>
    private async Task<BookChatContext> ReadBookContextAsync(
        Guid bookId, string question, string language, AmbientChapterContext ambient, CancellationToken ct)
    {
        try
        {
            return await _bookContext.ReadAsync(bookId, question, language, ambient, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "Product chat's book-context reader THREW for book {BookId}, which its own contract says it " +
                "does not do for a broken source ({Fault}). The turn degrades to the honest book fail-safe " +
                "rather than to an answer about a manuscript nothing was read from.",
                bookId, BookChatFaults.BookUnavailable);
            return BookChatContext.None with { Faults = new[] { BookChatFaults.BookUnavailable } };
        }
    }

    /// <summary>
    /// The BOOK fail-safe, shaped like the guides one: an honest sentence, <c>isGrounded=false</c>, and a
    /// machine-readable reason. Reached only when NOTHING about the book could be read, not even the
    /// statuses. A deterministic string, because "never from priors" has to be a property of the code
    /// path, not of the model under a prompt. It costs the guides half of a mixed question, in a state
    /// where a confident answer would be the worse trade.
    /// </summary>
    private static ProductChatResponseDto BookFailSafe(string language, IReadOnlyList<string> faults)
    {
        var fault = faults.Count > 0 ? faults[0] : BookChatFaults.BookUnavailable;
        var answer = ChatLanguage.IsHebrew(language) ? BookUnreachableHe : BookUnreachableEn;

        return new ProductChatResponseDto(
            answer, Array.Empty<string>(), language, IsGrounded: false, FaultReason: fault,
            ArtifactRefs: Array.Empty<string>(), BookFaultReason: fault);
    }

    /// <summary>
    /// The input-token budget for this task, read off the SAME resolved config the provider itself
    /// uses for <c>num_ctx</c> and <c>num_predict</c> (<c>Ai:ProviderSettings:Ollama_ProductChat</c>
    /// today: 16384 minus 2048 minus the scaffolding reserve). Derived rather than hard-coded, so
    /// re-tuning the window moves the guard with it instead of leaving a stale constant behind.
    ///
    /// <para>ProductChat is outside <c>AiTierPolicy.TieredTasks</c> and has no book id, so it always
    /// resolves on the Fast rung - the same 2-argument resolution the router performs for it.</para>
    /// </summary>
    private int InputTokenBudget()
    {
        var options = _aiOptions.Value;
        return ProductChatBudget.InputTokenBudget(
            BookContextAssembler.ResolveNumCtxForTask(options, AiTaskType.ProductChat),
            BookContextAssembler.ResolveOutputReserveForTask(options, AiTaskType.ProductChat));
    }

    /// <summary>
    /// Says WHAT was given up and WHY, at Warning, because a prompt that quietly shed its context is
    /// indistinguishable from one that never had any once the answer comes back.
    /// </summary>
    private void LogTrim(ProductChatBudget.Composition composed, int cappedTurns)
    {
        if (composed.Trimmed)
        {
            _logger.LogWarning(
                "Product chat TRIMMED the prompt to fit the context budget: ~{EstimatedTokens} estimated input " +
                "tokens against {BudgetTokens}. Dropped {DroppedTurns} of {CappedTurns} history turn(s), oldest " +
                "first, {DroppedGuideCount} guide(s) [{DroppedGuideIds}] and {DroppedBookCount} book-artifact " +
                "ref(s) [{DroppedBookRefs}]. History is given up BEFORE guides and book artifacts on " +
                "purpose: an answer missing conversation context is recoverable, an answer missing its source is " +
                "the ungrounded answer this feature exists to prevent. Guides kept: [{KeptGuideIds}]. " +
                "Book artifacts kept: [{KeptBookRefs}].",
                composed.EstimatedTokens, composed.BudgetTokens, composed.DroppedTurns, cappedTurns,
                composed.DroppedGuideIds.Count, string.Join(", ", composed.DroppedGuideIds),
                composed.DroppedBookRefs.Count, string.Join(", ", composed.DroppedBookRefs),
                string.Join(", ", Ids(composed.Guides)),
                string.Join(", ", composed.BookBlocks.SelectMany(b => b.References)));
        }

        if (composed.StillOverBudget)
        {
            _logger.LogWarning(
                "Product chat prompt STILL exceeds the context budget after trimming: ~{EstimatedTokens} " +
                "estimated input tokens against {BudgetTokens}, with {GuideCount} guide(s) [{KeptGuideIds}], " +
                "{HistoryTurns} history turn(s) and {BookBlockCount} undroppable book artifact(s) " +
                "[{KeptBookRefs}]. Nothing further can be given up without giving up the grounding " +
                "itself, so it is sent as is and the runtime may truncate it from the START. Widen " +
                "Ai:ProviderSettings:Ollama_ProductChat NumCtx or shorten the guides.",
                composed.EstimatedTokens, composed.BudgetTokens, composed.Guides.Count,
                string.Join(", ", Ids(composed.Guides)), composed.History.Count,
                composed.BookBlocks.Count,
                string.Join(", ", composed.BookBlocks.SelectMany(b => b.References)));
        }
    }

    /// <summary>
    /// The last <see cref="MaxHistoryTurns"/> non-blank turns, oldest first, each truncated to
    /// <see cref="MaxHistoryTurnChars"/>. Blank turns are dropped BEFORE the cap so a client padding
    /// its transcript with empties cannot push real context out of the window.
    /// </summary>
    internal static IReadOnlyList<ProductChatTurn> CapHistory(IReadOnlyList<ProductChatTurnDto>? history)
    {
        if (history == null || history.Count == 0) return Array.Empty<ProductChatTurn>();

        return history
            .Where(t => !string.IsNullOrWhiteSpace(t.Content))
            .TakeLast(MaxHistoryTurns)
            .Select(t => new ProductChatTurn(
                IsUser: !string.Equals(t.Role, "assistant", StringComparison.OrdinalIgnoreCase),
                Content: Truncate(t.Content!.Trim(), MaxHistoryTurnChars)))
            .ToList();
    }

    private static string Truncate(string text, int max)
        => text.Length <= max ? text : text[..max];

    private static IEnumerable<string> Ids(IReadOnlyList<GuideDocument> guides)
        => guides.Select(g => g.Id).Distinct(StringComparer.OrdinalIgnoreCase);

    private static ProductChatResponseDto FailSafe(string language, string fault)
    {
        var isHebrew = ChatLanguage.IsHebrew(language);
        var answer = fault is ProductChatFaults.ModelUnavailable or ProductChatFaults.EmptyAnswer
            ? (isHebrew ? AnswerUnavailableHe : AnswerUnavailableEn)
            : (isHebrew ? GuidesUnreachableHe : GuidesUnreachableEn);

        // ArtifactRefs is EMPTY and BookFaultReason is NULL on every guides fail-safe: the guides half
        // failed, which says nothing about the book half and must not be reported as if it did.
        return new ProductChatResponseDto(
            answer, Array.Empty<string>(), language, IsGrounded: false, FaultReason: fault,
            ArtifactRefs: Array.Empty<string>(), BookFaultReason: null);
    }
}
