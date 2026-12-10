namespace Pagedraft.Api.Services.Chat;

/// <summary>
/// What kind of question this turn is. While <c>ProductChat:RoutingEnabled</c> is off,
/// <c>ProductChatService</c> forces <see cref="Union"/>; the other three each carry a per-route prompt.
/// </summary>
public enum ChatRoute
{
    /// <summary>A question about PageDraft itself: its screens, its passes, its import and export. The
    /// guides are the grounding and the guides-only contract applies.</summary>
    Product,

    /// <summary>A question about the author's own manuscript. The BOOK section is the grounding.</summary>
    Book,

    /// <summary>A writing or literature question that is about neither. It gets a block that lets
    /// Show answer from his own knowledge instead of narrating which source failed him.</summary>
    General,

    /// <summary>
    /// Everything else, and the fallback of the whole layer: anything mixed, anything unmatched, and every
    /// turn while routing is off resolves here, so a misroute lands on Union. Its book-less arm says the
    /// same "I can only see a book while it is open" as the deterministic path
    /// (<see cref="ProductChatRouter.AsksAboutABookThatIsNotOpen"/>).
    /// </summary>
    Union,
}

/// <summary>
/// The deterministic question router for Show. Pure: no model, clock, filesystem, database or
/// randomness. Not an LLM pre-call: with <c>OLLAMA_NUM_PARALLEL=1</c> on an 8GB GPU a classifier call
/// serializes in front of every answer, and a word-list router is testable to the byte.
///
/// <para>The book-content lexicon is not written here: it is
/// <see cref="BookArtifactSelector.BookContentWords"/>, derived from the vocabularies that drive book
/// retrieval, matched with the same <see cref="BookArtifactSelector.ContainsAnyWord"/>. A second copy
/// would drift, and the router would route Book while the selector retrieved nothing, or the reverse.</para>
///
/// <para>Blind spot: there is no character register, so a question that names only the cast ("how do I
/// strengthen the romance between Ruby and Flo?") carries no book token and, asked with the book open,
/// resolves to <see cref="ChatRoute.Union"/>; <c>ProductChatRouterTests</c> pins it. Closing it needs the
/// register, a database read that would make this class impure.</para>
/// </summary>
public static class ProductChatRouter
{
    /// <summary>
    /// The <see cref="GuideSelector"/> top score at or above which the guides are taken to be a real
    /// answer to this question rather than the top of a weak field. Calibrated on real turns: a general
    /// craft question reaches 6.0 (two exact heading matches at <see cref="GuideSelector.HeadingWeight"/>
    /// 3.0) off the guides' incidental vocabulary, so a bar at 6.0 routes it Product and it is refused.
    ///
    /// <para>Only a positive signal: a score at or above it adds Product, a score below removes nothing.
    /// <see cref="GuideSelector"/> never decides "no coverage", and a router that read a weak score as a
    /// refusal would be making the decision that contract leaves to the model.</para>
    /// </summary>
    public const double StrongGuideTopScore = 7.0;

    /// <summary>
    /// The default English product documents floor. It is 0.0, the kill switch: the withholding in
    /// <see cref="WithholdsProductDocuments"/> is off on every turn. The operational value is
    /// <see cref="ProductChatOptions.EnglishProductDocumentsFloor"/>, config so it changes without a deploy.
    ///
    /// <para>Do not re-enable it at <see cref="RolledBackEnglishProductDocumentsFloor"/>. Measured in place,
    /// the lever did not reduce English source-narration, and the withheld turns invented PageDraft
    /// behaviour the guides never describe. The mechanism and its tests are kept as the record; the
    /// measurement is in <c>docs/PRODUCT_CHAT_PROMPT_ATTEMPTS.md</c>. Re-enabling moves this constant, the
    /// options default and the shipped <c>ProductChat:EnglishProductDocumentsFloor</c> key together, and
    /// changes <c>ProductChatRouterTests.TheShippedFloor_WithholdsOnNoTurn</c> and
    /// <c>ProductChatRoutedAnswerTests.TheShippedConfiguration_SendsDocumentsOnEveryEnglishProductTurn</c>.</para>
    /// </summary>
    public const double EnglishProductDocumentsFloor = 0.0;

    /// <summary>
    /// The floor the withholding lever was fitted at before it was turned off. Nothing in the application
    /// reads it; tests pass it to <see cref="WithholdsProductDocuments"/> explicitly. It is a value fitted
    /// to one question set, not a calibrated constant: below it an English product turn is handed no
    /// documents and no citation sentence, the General route's treatment.
    ///
    /// <para>Hebrew is excluded on purpose; do not "fix" the asymmetry. Hebrew product questions the
    /// guides cover answer correctly at scores below this floor, and a Hebrew cut would replace those
    /// answers with a refusal. <c>ProductChatRouterTests</c> pins both halves.</para>
    /// </summary>
    public const double RolledBackEnglishProductDocumentsFloor = 4.0;

    /// <summary>
    /// Whether this turn's documents are WITHHELD: the English product route, below
    /// <paramref name="documentsFloor"/>. Off as shipped: the default floor is
    /// <see cref="EnglishProductDocumentsFloor"/>, 0.0, so it returns false on every turn unless a caller
    /// passes a positive floor, as the tests do. Read <see cref="EnglishProductDocumentsFloor"/> before
    /// turning it on.
    ///
    /// <para>Not part of <see cref="Resolve"/> on purpose: the route is pinned language-independent and
    /// this decision is not. A route says what kind of question the turn is; this says what grounding it
    /// gets. The language test asks for <see cref="ChatLanguage.English"/>, not "not Hebrew", so a language
    /// this layer does not serve keeps its documents.</para>
    /// </summary>
    /// <param name="route">The APPLIED route, not the resolved one: with routing off it is
    /// <see cref="ChatRoute.Union"/> and nothing here fires, so the flag rolls this lever back too.</param>
    /// <param name="language">The answer's language, already resolved by <see cref="ChatLanguage.Detect"/>.</param>
    /// <param name="guideTopScore">The best <see cref="GuideSelector"/> score for this question, the same
    /// value <see cref="Resolve"/> was given.</param>
    /// <param name="documentsFloor">The floor to apply. Zero or less means the lever is off.</param>
    public static bool WithholdsProductDocuments(
        ChatRoute route, string? language, double guideTopScore,
        double documentsFloor = EnglishProductDocumentsFloor)
    {
        if (route != ChatRoute.Product) return false;
        if (!string.Equals(language, ChatLanguage.English, StringComparison.OrdinalIgnoreCase)) return false;
        if (documentsFloor <= 0.0) return false;

        return guideTopScore < documentsFloor;
    }

    /// <summary>
    /// Product-surface vocabulary: the things PageDraft has, as an author would name them. Matched
    /// whole-word against the raw question. The matched list is <see cref="ProductSurfaceWords"/>: these
    /// English literals, the Hebrew verbs, and the Hebrew nouns crossed with their clitics minus the
    /// exclusions.
    ///
    /// <para>"guide"/"מדריך" is deliberately absent: an author who names the guides to rule them out
    /// ("... לא במדריכים", "not in the guides") is asking about the book, and the word would route that
    /// turn Product. Whether the guides can answer is <see cref="StrongGuideTopScore"/>'s job.</para>
    /// </summary>
    private static readonly string[] ProductSurfaceWordsEnglish =
    {
        "pagedraft", "import", "importing", "imported", "export", "exporting", "exported", "exports",
        "docx", "epub", "pdf", "upload", "download", "button", "buttons", "screen", "panel", "dashboard",
        "settings", "setting", "app", "editor", "toolbar", "menu", "shortcut", "shortcuts", "keyboard",
        "login", "account", "subscription", "proofread", "sidebar", "tab", "tabs",
    };

    /// <summary>
    /// The Hebrew product NOUNS, bare. Every clitic-prefixed surface an author writes is generated from
    /// these by <see cref="HebrewProductClitics"/>; nothing here carries a prefix of its own.
    /// </summary>
    private static readonly string[] HebrewProductNouns =
    {
        "ייבוא", "ייצוא", "כפתור", "כפתורים", "מסך", "מסכים", "חלונית", "פאנל",
        "הגדרות", "הגדרה", "אפליקציה", "עורך", "סרגל", "תפריט", "קיצור", "קיצורים",
        "מקלדת", "התחברות", "חשבון", "מנוי", "מערכת", "תוכנה", "לשונית", "הגהה",
    };

    /// <summary>
    /// The Hebrew VERB surfaces, which take none of these clitics and are therefore listed literally.
    /// </summary>
    private static readonly string[] HebrewProductVerbs =
    {
        "לייבא", "מייבא", "מייבאים", "לייצא", "מייצא", "מייצאים",
    };

    /// <summary>
    /// The single-letter clitics that attach to the front of a Hebrew noun. Whole-word matching is exact,
    /// so <c>מסך</c> does not match inside <c>במסך</c>, and a product question written with the prefix
    /// would carry no product signal. A closed enumeration of surfaces (<see cref="BookArtifactSelector"/>'s
    /// convention for <c>פרק</c>/<c>בפרק</c>), not a stemmer; generated, because a hand-typed cross product
    /// goes stale one noun at a time.
    /// </summary>
    private static readonly string[] HebrewProductClitics = { "", "ה", "ב", "ל", "מ", "מה", "ש" };

    /// <summary>
    /// Cells of the clitic cross product that are ordinary Hebrew, excluded by hand and listed here so the
    /// exclusion is auditable: <c>בחשבון</c> is the idiom "לקחת בחשבון" (to take into account), common in
    /// craft prose, and <c>מחשבון</c> is "calculator".
    /// </summary>
    private static readonly HashSet<string> HebrewProductSurfaceExclusions =
        new(StringComparer.Ordinal) { "בחשבון", "מחשבון" };

    /// <summary>THE PRODUCT LEXICON AS MATCHED. See <see cref="ProductSurfaceWordsEnglish"/> for what this
    /// vocabulary is for and what is deliberately absent from it.</summary>
    private static readonly string[] ProductSurfaceWords = ProductSurfaceWordsEnglish
        .Concat(HebrewProductVerbs)
        .Concat(
            from noun in HebrewProductNouns
            from clitic in HebrewProductClitics
            select clitic + noun)
        .Where(w => !HebrewProductSurfaceExclusions.Contains(w))
        .Distinct(StringComparer.Ordinal)
        .ToArray();

    /// <summary>
    /// Writing-craft vocabulary: general questions about writing that Show may answer from his own
    /// knowledge.
    ///
    /// <para>Shares no word with <see cref="BookArtifactSelector.BookContentWords"/>: the review dimensions
    /// ("plot", "pacing", "tone" and the rest) are craft words too, but they drive retrieval there, and a
    /// copy here would make every dimension question mixed. Shares none with
    /// <see cref="ProductSurfaceWords"/> either, so "style"/"סגנון" (PageDraft has a Style Baseline) is in
    /// neither list.</para>
    /// </summary>
    private static readonly string[] WritingCraftWords =
    {
        // English
        "write", "writing", "writes", "rewrite", "dialogue", "dialog", "metaphor", "metaphors", "simile",
        "prose", "narrator", "narration", "foreshadowing", "exposition", "subtext", "backstory", "genre",
        "novel", "fiction", "storytelling", "craft", "romance", "romantic", "tension", "conflict",
        "climax", "suspense", "imagery", "adjective", "adjectives", "adverb", "adverbs", "sentence",
        "sentences", "paragraph", "paragraphs",
        // Hebrew
        "כתיבה", "הכתיבה", "לכתוב", "כותבים", "כותב", "לשכתב", "דיאלוג", "הדיאלוג", "דיאלוגים",
        "מטאפורה", "מטאפורות", "דימוי", "דימויים", "פרוזה", "נרטיב", "רמיזה", "ז'אנר",
        "רומן", "רומנטי", "הרומנטי", "רומנטית", "הרומנטית", "מתח", "המתח", "קונפליקט", "שיא",
        "תיאור", "התיאור", "תיאורים", "משפט", "משפטים", "פסקה", "פסקאות",
        "ספרות", "ספרותי", "ספרותית", "ספרותיים",
    };

    /// <summary>
    /// Verbs that act on a chapter as an object of the app (add, delete, split) rather than as a place with
    /// contents. Only together with a <see cref="BookArtifactSelector.BookLocationWords"/> hit are they a
    /// product signal (<see cref="RouteSignals.ProductHowTo"/>): alone, "how do I create a convincing
    /// villain?" is a craft question and must not route Product.
    ///
    /// <para>Deliberately out: "move"/"moving" and "משנים" (generic in craft prose); the singular
    /// participles "מוחק"/"מוסיף", the form a character takes in a book question ("מה אדם מוחק בפרק 3?");
    /// "export"/"import", already in <see cref="ProductSurfaceWords"/>, so "How do I export chapter 3?" is
    /// mixed, which is Union (a row <c>ProductChatRouterTests</c> pins).</para>
    /// </summary>
    private static readonly string[] StructureVerbWords =
    {
        // English
        "add", "adding", "create", "creating", "delete", "deleting", "remove", "removing",
        "rename", "renaming", "reorder", "reordering", "rearrange", "rearranging",
        "split", "splitting", "merge", "merging", "duplicate", "duplicating", "insert", "inserting",
        // Hebrew
        "להוסיף", "מוסיפים", "ליצור", "יוצרים", "למחוק", "מוחקים", "להסיר", "מסירים",
        "לשכפל", "משכפלים", "לפצל", "מפצלים", "לאחד", "מאחדים", "לסדר", "מסדרים",
    };

    /// <summary>
    /// What the question said, before any decision is taken about it. Exposed so callers build on the
    /// signals rather than re-deriving them, notably for the book question with no book open, which
    /// <see cref="Resolve"/> does not report as <see cref="ChatRoute.Book"/> (no bookId, no BOOK section)
    /// and <see cref="AsksAboutABookThatIsNotOpen"/> answers instead.
    /// </summary>
    /// <param name="BookContent">A book-content word from the shared lexicon occurs in the question.</param>
    /// <param name="BookDeictic">A deictic marker occurs ("this", "current", "זה", "הנוכחי"). Only
    /// meaningful when a book is open, which is why <see cref="Resolve"/> reads it under that
    /// condition.</param>
    /// <param name="ProductSurface">A product-surface word occurs.</param>
    /// <param name="WritingCraft">A writing-craft word occurs.</param>
    /// <param name="StrongGuideMatch">The guide corpus scored at or above
    /// <see cref="StrongGuideTopScore"/> for this question.</param>
    /// <param name="ProductHowTo">A <see cref="StructureVerbWords"/> hit AND a manuscript-LOCATION hit:
    /// the question is about doing something to a chapter, not about what is in one.</param>
    public readonly record struct RouteSignals(
        bool BookContent,
        bool BookDeictic,
        bool ProductSurface,
        bool WritingCraft,
        bool StrongGuideMatch,
        bool ProductHowTo = false);

    /// <summary>Reads every signal off one question. Pure; see <see cref="Resolve"/> for what is done
    /// with them.</summary>
    public static RouteSignals Analyze(string? question, double guideTopScore = 0.0)
    {
        var text = question ?? string.Empty;
        if (string.IsNullOrWhiteSpace(text))
            return new RouteSignals(false, false, false, false, false);

        return new RouteSignals(
            BookContent: BookArtifactSelector.ContainsAnyWord(text, BookArtifactSelector.BookContentWords),
            BookDeictic: BookArtifactSelector.ContainsAnyWord(text, BookArtifactSelector.BookDeicticWords),
            ProductSurface: BookArtifactSelector.ContainsAnyWord(text, ProductSurfaceWords),
            WritingCraft: BookArtifactSelector.ContainsAnyWord(text, WritingCraftWords),
            StrongGuideMatch: guideTopScore >= StrongGuideTopScore,
            ProductHowTo: BookArtifactSelector.ContainsAnyWord(text, StructureVerbWords)
                          && BookArtifactSelector.ContainsAnyWord(
                              text, BookArtifactSelector.BookLocationWords));
    }

    /// <summary>
    /// The route for one turn. Each rule requires the other families to be absent, so a question carrying
    /// two families falls through to <see cref="ChatRoute.Union"/> with no tie-break to maintain:
    /// <list type="number">
    ///   <item>Blank: Union.</item>
    ///   <item>A product signal (a lexicon hit, a strong guide top score or a
    ///     <see cref="RouteSignals.ProductHowTo"/>) and no book signal: <see cref="ChatRoute.Product"/>.</item>
    ///   <item>A book signal, a book open and no product signal: <see cref="ChatRoute.Book"/>. Without a
    ///     bookId there is no BOOK section to answer from, so a book question with no book open is Union.</item>
    ///   <item>A craft signal, NO book open and no other family: <see cref="ChatRoute.General"/>. With a
    ///     book open a craft question may be about this book (the difference is in proper nouns the router
    ///     cannot resolve), so it is mixed and stays Union, which keeps the briefs, register and findings.</item>
    ///   <item>Everything else: Union.</item>
    /// </list>
    /// </summary>
    /// <param name="question">The author's raw question. Null or blank routes Union.</param>
    /// <param name="hasBookId">Whether the request carried a bookId, i.e. whether there is a BOOK section.</param>
    /// <param name="language">Accepted and deliberately not consulted: every lexicon is bilingual and matched
    /// against the raw question, so a mixed-script question cannot route differently by which way language
    /// detection fell. <c>ProductChatRouterTests</c> pins it by resolving the table once per language.</param>
    /// <param name="guideTopScore">The best <see cref="GuideSelector"/> score, the one the caller computed
    /// when it selected the guides, so the router and the retrieval never disagree on the match.</param>
    public static ChatRoute Resolve(
        string? question, bool hasBookId, string language, double guideTopScore = 0.0)
    {
        _ = language;   // see the parameter doc: pinned as language-independent, not forgotten.

        if (string.IsNullOrWhiteSpace(question)) return ChatRoute.Union;

        var signals = Analyze(question, guideTopScore);
        return Resolve(signals, hasBookId);
    }

    /// <summary>
    /// A question about a place inside a manuscript with no book open. Not a route: <c>ProductChatService</c>
    /// answers it with a fixed localized sentence and no model call, so "Show never claims the book feature
    /// is coming" is a property of the code path rather than of the model's compliance.
    ///
    /// <para>Keyed on <see cref="BookArtifactSelector.BookLocationWords"/>, not the full book lexicon, which
    /// also carries the review dimensions: "how do I improve the pacing?" is a craft question, not a reason
    /// to say "open a book first". Every other signal vetoes, <see cref="RouteSignals.ProductHowTo"/>
    /// included ("how do I add a chapter?" routes Product): a mixed question is never answered here.</para>
    /// </summary>
    public static bool AsksAboutABookThatIsNotOpen(
        string? question, bool hasBookId, double guideTopScore = 0.0)
    {
        if (hasBookId || string.IsNullOrWhiteSpace(question)) return false;

        var signals = Analyze(question, guideTopScore);
        if (signals.ProductSurface || signals.StrongGuideMatch
            || signals.WritingCraft || signals.ProductHowTo) return false;

        return BookArtifactSelector.ContainsAnyWord(question, BookArtifactSelector.BookLocationWords);
    }

    /// <summary>The rules, over already-read signals. Split out so a test can drive a signal
    /// combination directly instead of reverse-engineering a question that produces it.</summary>
    public static ChatRoute Resolve(RouteSignals signals, bool hasBookId)
    {
        var product = signals.ProductSurface || signals.StrongGuideMatch || signals.ProductHowTo;

        // A deictic marker only points at the book when there IS a book: "this" in a book-less turn is
        // ordinary English. A product how-to withdraws the book signal its location raised: in "How do I
        // delete a chapter?" the verb says "chapter" means the app's chapter list, so the turn is Product,
        // not mixed (Union, which answers a product how-to from the guides only by luck).
        var book = (signals.BookContent && !signals.ProductHowTo)
                   || (signals.BookDeictic && hasBookId);

        if (product && !book) return ChatRoute.Product;
        if (hasBookId && book && !product) return ChatRoute.Book;
        if (signals.WritingCraft && !hasBookId && !book && !product) return ChatRoute.General;

        return ChatRoute.Union;
    }
}
