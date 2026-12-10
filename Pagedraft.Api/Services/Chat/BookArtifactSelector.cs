using Pagedraft.Api.Models;
using Pagedraft.Api.Services.Analysis;

namespace Pagedraft.Api.Services.Chat;

/// <summary>
/// Which chapters, characters and review dimensions a chat question names over the BOOK's artifacts, and
/// which chapters' raw text it earns. The same keys that pick briefs pick the raw text, and a question
/// that names no location never escalates.
///
/// <para>PURE AND DETERMINISTIC (no model, clock, database or randomness), so the chapter an answer was
/// built from is pinned by cheap tests; the database side is <see cref="BookChatContextReader"/>. It
/// reuses only <see cref="GuideSelector.Tokenize"/> and <see cref="GuideSelector.InflectionKeys"/> (one
/// implementation of the author's Hebrew morphology); the guide scorer reads headings book artifacts do
/// not have. The tokenizer drops single-character tokens ("chapter 7" becomes <c>{chapter}</c>), so
/// chapter numbers are read off the RAW question.</para>
///
/// <para>The chapter open on screen answers "this chapter" under three rules held by the code's shape:
/// explicit beats ambient, only a chapter-shaped question consults it, and the resolving tier decides
/// whether raw text is spent (see <see cref="Select"/>). Over the ~700-line ceiling on purpose: each word
/// list sits beside its reason. Measured failures: <c>docs/PRODUCT_CHAT_PROMPT_ATTEMPTS.md</c>.</para>
/// </summary>
public static class BookArtifactSelector
{
    /// <summary>
    /// The words that introduce a chapter number, in both languages, including the Hebrew single-letter
    /// clitics that attach to the front of <c>פרק</c> (be/ke/le/me/she/vav + the definite article). A
    /// CLOSED set: this is a location vocabulary, not a stemmer, and it is matched against the raw
    /// question rather than against tokens so the number beside it survives (see the class doc).
    /// </summary>
    private static readonly string[] ChapterWords =
    {
        "chapter", "chap", "ch",
        "פרק", "בפרק", "מפרק", "לפרק", "הפרק", "ופרק", "שפרק", "פרקים"
    };

    /// <summary>Scene-reference words. A scene reference is a LOCATION CUE that resolves to its parent
    /// chapter - see <see cref="Select"/> for why it can never resolve to the scene's own text.</summary>
    private static readonly string[] SceneWords = { "scene", "סצנה", "בסצנה", "הסצנה", "תמונה" };

    /// <summary>
    /// PLURAL location words, excluded from every ambient rule. "כמה פרקים יש בספר" is a
    /// question about the whole book, so narrowing it to the one chapter that happens to be open would
    /// both answer the wrong question and spend an escalation on it. English needs no twin: "chapters" is
    /// not in <see cref="ChapterWords"/> at all, and <see cref="MatchesWordAt"/>'s trailing-letter check
    /// already refuses to match "chapter" inside "chapters".
    /// </summary>
    private static readonly string[] PluralLocationWords = { "פרקים" };

    /// <summary>
    /// The SINGULAR location vocabulary the ambient rules read: <see cref="ChapterWords"/> plus
    /// <see cref="SceneWords"/>, minus <see cref="PluralLocationWords"/>. DERIVED rather than re-typed, so
    /// a word added to the location vocabulary reaches the ambient rules automatically instead of leaving
    /// a second list to go stale.
    /// </summary>
    private static readonly string[] AmbientLocationWords = ChapterWords
        .Concat(SceneWords)
        .Where(w => !PluralLocationWords.Contains(w, StringComparer.Ordinal))
        .ToArray();

    /// <summary>
    /// DEICTIC MARKER WORDS: the closed vocabulary that turns a location word into a reference to the
    /// chapter the author is looking at right now.
    ///
    /// <para>Matched by the raw-text whole-word scan, never through <see cref="GuideSelector.Tokenize"/>:
    /// its stop list drops "this", "זה" and "זו", so "this chapter" and "the chapter" both tokenize to
    /// <c>{chapter}</c> and a token match cannot tell a deictic reference from a bare mention. No
    /// inflection tolerance: the surface forms are enumerated. Bare "זה" covers questions like "זה פרק
    /// שעבר עריכה...", and "הזו" is the feminine twin the scene words need ("הסצנה הזו").</para>
    /// </summary>
    private static readonly string[] DeicticMarkers =
    {
        "this", "current",
        "זה", "הזה", "זו", "הזו", "נוכחי", "הנוכחי", "שאני"
    };

    /// <summary>
    /// Positional words that name a place in the book without naming a chapter ("the first chapter",
    /// "how does it end"). They are a LOCATION CUE only: paired with a register-resolved character name
    /// they license escalation, and alone they do not.
    /// </summary>
    private static readonly (string Word, bool IsStart)[] PositionalWords =
    {
        ("first", true), ("opening", true), ("beginning", true), ("start", true), ("starts", true),
        ("last", false), ("final", false), ("ending", false), ("ends", false), ("end", false),
        ("ראשון", true), ("הראשון", true), ("ראשונה", true), ("פתיחה", true), ("בפתיחה", true),
        ("התחלה", true), ("בהתחלה", true), ("מתחיל", true),
        ("אחרון", false), ("האחרון", false), ("אחרונה", false), ("סיום", false), ("בסיום", false),
        ("סוף", false), ("בסוף", false), ("מסתיים", false)
    };

    /// <summary>
    /// The subset of <see cref="PositionalWords"/> that names WHICH CHAPTER rather than a place inside
    /// one. "the first chapter" / "בפרק האחרון" identifies a chapter as surely as a number does, so it
    /// BLOCKS the ambient substitution exactly as an out-of-range explicit number does.
    ///
    /// <para>The narrow half on purpose: "opening"/"beginning"/"start"/"end", "פתיחה"/"התחלה"/"סוף"/"סיום"
    /// and the verb forms read as "the end OF the chapter" as often as "the last chapter". Leaving one out
    /// costs tier 3 (ranking only, no raw text, nothing asked); putting one in wrongly makes Show ask
    /// "which chapter?" about the chapter open on screen. Read only by the ambient tiers:
    /// <see cref="PositionalCue"/> reads the WHOLE vocabulary, so "how does Miriam's story end" still pairs
    /// to the last chapter.</para>
    /// </summary>
    private static readonly string[] ChapterOrdinalWords =
    {
        "first", "last", "final",
        "ראשון", "הראשון", "ראשונה", "אחרון", "האחרון", "אחרונה"
    };

    /// <summary>
    /// The Hebrew surface forms of the six review dimensions, keyed to the SAME canonical slugs
    /// <see cref="BookReviewService.Dimensions"/> declares. Reused rather than
    /// re-invented: a dimension question must never be able to name a seventh dimension that exists
    /// nowhere else in the product. English forms are the slugs themselves plus the inflections the
    /// tokenizer produces.
    /// </summary>
    private static readonly (string Canonical, string[] Surfaces)[] DimensionVocabulary =
    {
        ("plot",       new[] { "plot", "plots", "storyline", "עלילה", "בעלילה", "העלילה", "עלילתי" }),
        ("character",  new[] { "character", "characters", "cast", "דמות", "הדמות", "דמויות", "הדמויות", "אופי" }),
        ("pacing",     new[] { "pacing", "pace", "rhythm", "קצב", "הקצב", "בקצב", "קצביות" }),
        ("tone",       new[] { "tone", "voice", "mood", "טון", "הטון", "נימה", "הנימה", "אווירה" }),
        ("theme",      new[] { "theme", "themes", "thematic", "motif", "motifs", "נושא", "הנושא", "נושאים", "מוטיב", "מוטיבים", "תמה" }),
        ("continuity", new[] { "continuity", "consistency", "consistent", "רציפות", "עקביות", "המשכיות", "סתירה", "סתירות" })
    };

    /// <summary>
    /// Title tokens too generic to identify a chapter on their own. A book whose chapter titles are
    /// literally "פרק 3" tokenizes to <c>{פרק}</c>, and without this guard ANY question containing the
    /// word "chapter" would title-match EVERY chapter in the book - selecting the whole manuscript as
    /// the answer's grounding.
    /// </summary>
    private static readonly HashSet<string> GenericTitleTokens = new(StringComparer.Ordinal)
    {
        "chapter", "part", "prologue", "epilogue", "section", "scene", "book",
        "פרק", "פרקים", "חלק", "פרולוג", "אפילוג", "מבוא", "סצנה"
    };

    /// <summary>
    /// The manuscript-LOCATION half of <see cref="BookContentWords"/> (chapter and scene words), exposed on
    /// its own for the router's deterministic "open the book first so I can see it", which answers WITHOUT
    /// a model call. Keep that answer keyed on locations only: the dimension half is craft vocabulary too,
    /// so keyed on the full lexicon "how do I improve the pacing?" with no book open would get "open the
    /// book" instead of an answer, while "what happens in chapter 3?" is rightly caught.
    ///
    /// <para>Unlike <see cref="AmbientLocationWords"/> it keeps the plural: with no book open, "כמה פרקים
    /// יש בספר שלי" is about a manuscript nothing can see, and the honest answer is the same.</para>
    /// </summary>
    internal static readonly IReadOnlyList<string> BookLocationWords = ChapterWords
        .Concat(SceneWords)
        .Distinct(StringComparer.Ordinal)
        .ToArray();

    /// <summary>
    /// The book-content lexicon <see cref="ProductChatRouter"/> routes on: <see cref="BookLocationWords"/>
    /// plus the <see cref="DimensionVocabulary"/> surfaces. DERIVED, never re-typed: a word added to the
    /// selector's vocabulary must reach the router, or the router routes Book for a question the selector
    /// retrieves nothing for, or the reverse, and neither side can see that drift.
    ///
    /// <para>Not included: <see cref="PositionalWords"/>, because "first"/"end"/"סוף" place anything at all
    /// and would route product questions to Book; and <see cref="DeicticMarkers"/>, exposed separately as
    /// <see cref="BookDeicticWords"/> because they point at a book only when one is open. A question naming
    /// only the manuscript's characters carries none of these words (the cast is in the register, behind a
    /// database read); the router documents that blind spot and pins it.</para>
    /// </summary>
    internal static readonly IReadOnlyList<string> BookContentWords = BookLocationWords
        .Concat(DimensionVocabulary.SelectMany(d => d.Surfaces))
        .Distinct(StringComparer.Ordinal)
        .ToArray();

    /// <summary>The deictic markers, exposed for <see cref="ProductChatRouter"/>. The SAME array
    /// the ambient rules read, so a marker added for retrieval reaches routing too.</summary>
    internal static IReadOnlyList<string> BookDeicticWords => DeicticMarkers;

    /// <summary>
    /// One reference the question made that names more than one chapter of THIS book: a NUMBER (two
    /// chapters both titled "פרק 8", from a manuscript that restarts its numbering inside a part) or a
    /// TITLE (a book whose chapters are named for their POV character, many of them titled "רוני").
    /// </summary>
    /// <param name="Reference">What the author called it, ready to quote: "chapter 8", or a quoted title.
    /// Rendered here so the note cannot describe the reference differently from how it was resolved.</param>
    /// <param name="CandidateOrders">Every chapter that claims it, ascending. Always two or more.</param>
    /// <param name="ChapterNumber">The number the author WROTE, or null for a title. This selector has no
    /// language (it is retrieval, keyed on the BOOK's), so <paramref name="Reference"/> holds the English
    /// literal "chapter 8" on every turn; the number lets the renderer say "פרק 8" in a Hebrew answer. A
    /// title is the book's own data and is never re-rendered.</param>
    public sealed record ChapterReferenceAmbiguity(
        string Reference, IReadOnlyList<int> CandidateOrders, int? ChapterNumber = null);

    /// <summary>
    /// What one question asked for, in book terms. Every list is deduped and in a DETERMINISTIC order
    /// (chapter orders ascending, character names in register order, dimensions in
    /// <see cref="BookReviewService.Dimensions"/> declaration order), so a caller can log it and a test
    /// can assert it without sorting first.
    /// </summary>
    /// <param name="ChapterOrders">Chapters the question NAMED, by <c>Chapter.Order</c> - explicitly by
    /// number, by a distinctive title match, or via a scene reference resolved to its parent chapter.</param>
    /// <param name="CharacterNames">Canonical register names (never aliases, never suppressed entries)
    /// the question resolved to.</param>
    /// <param name="Dimensions">Canonical review-dimension slugs the question named.</param>
    /// <param name="HasLocationCue">True when the question carries ANY location shape: a named chapter,
    /// a scene reference, or a positional word.</param>
    /// <param name="EscalationChapterOrders">The chapters whose RAW TEXT the question earned, ascending.
    /// Empty for every question that names no location - the default, by design.</param>
    public sealed record BookQuestionKeys(
        IReadOnlyList<int> ChapterOrders,
        IReadOnlyList<string> CharacterNames,
        IReadOnlyList<string> Dimensions,
        bool HasLocationCue,
        IReadOnlyList<int> EscalationChapterOrders)
    {
        public static BookQuestionKeys Empty { get; } = new(
            Array.Empty<int>(), Array.Empty<string>(), Array.Empty<string>(), false, Array.Empty<int>());

        /// <summary>
        /// References the question made that name MORE THAN ONE chapter of this book, with the candidates:
        /// one number on two chapters (a manuscript that restarts its numbering inside a part) or one title
        /// on many. Only ambiguity the BOOK has: <see cref="Select"/> resolves the 0-based/1-based reading
        /// of a number deterministically, so it never lands here. Empty in the common case.
        ///
        /// <para>The candidate orders ride with the reference because two chapters both called "chapter 8"
        /// can only be told apart by where they sit in the book.</para>
        /// </summary>
        public IReadOnlyList<ChapterReferenceAmbiguity> AmbiguousChapterNumbers { get; init; }
            = Array.Empty<ChapterReferenceAmbiguity>();

        /// <summary>How many chapters the book has, so a note can say what the author's numbers RANGE over
        /// ("this book has 32 chapters") instead of only that their number missed. Zero when the selection
        /// ran against no chapters at all.</summary>
        public int ChapterCount { get; init; }

        /// <summary>
        /// Chapter numbers the question NAMED that the book does not have ("chapter 40" on a 10-chapter
        /// book), ascending. Empty in the ordinary case.
        ///
        /// <para>Recorded rather than dropped, because an explicit reference that failed is still explicit:
        /// it BLOCKS the ambient substitution (with <see cref="ChapterOrders"/> empty, the open chapter would
        /// otherwise answer for chapter 40) and makes the question chapter-shaped for
        /// <see cref="NeedsChapterClarification"/>.</para>
        /// </summary>
        public IReadOnlyList<int> UnresolvedChapterNumbers { get; init; } = Array.Empty<int>();

        /// <summary>Which of the three tiers resolved the AMBIENT chapter, if any.
        /// <see cref="AmbientChapterMatch.None"/> whenever no ambient chapter was supplied, the question
        /// was not chapter-shaped, or an explicit reference already answered the question.</summary>
        public AmbientChapterMatch AmbientMatch { get; init; } = AmbientChapterMatch.None;

        /// <summary>The ambient chapter's order when it was actually USED, null otherwise. It is also in
        /// <see cref="ChapterOrders"/>; carried separately so a caller can log and a test can assert
        /// WHETHER the ambient key was consulted, which a list of orders cannot say.</summary>
        public int? AmbientChapterOrder { get; init; }

        /// <summary>
        /// True when Show should ASK which chapter the question is about, derived from this selection with
        /// no model call (<see cref="NeedsClarification"/>).
        ///
        /// <para>It requires <c>ChapterOrders</c> AND <c>EscalationChapterOrders</c> to be empty, so "a
        /// chapter resolved or its prose was carried" and "Show asks which chapter" cannot both hold: asking
        /// "which chapter?" about a chapter the turn is grounded in is a failure, not a safe default.</para>
        /// </summary>
        public bool NeedsChapterClarification { get; init; }

        /// <summary>True when the question resolved to nothing book-specific at all. The book-level
        /// brief and the statuses still ride along (they are the backbone), but no chapter, character or
        /// dimension key narrowed the selection.</summary>
        public bool IsEmpty =>
            ChapterOrders.Count == 0 && CharacterNames.Count == 0 && Dimensions.Count == 0;
    }

    /// <summary>
    /// Which of the three tiers resolved the ambient open chapter. The tier decides the
    /// SPEND: tiers 1 and 2 are escalation-eligible on the same terms as an explicit reference,
    /// tier 3 grounds and ranks only.
    /// </summary>
    public enum AmbientChapterMatch
    {
        /// <summary>No ambient resolution happened.</summary>
        None = 0,

        /// <summary>A deictic marker beside a location word: "this chapter", "בפרק הזה", "הפרק שאני
        /// עורך". Escalation-eligible.</summary>
        Deictic = 1,

        /// <summary>A bare location word plus another book-content signal - a resolved character name or a
        /// review dimension. The co-occurring signal is itself the evidence that this is a book-content
        /// question. Escalation-eligible.
        ///
        /// <para>A positional word is not a qualifying signal, and a chapter ordinal ("the last chapter")
        /// keeps the question out of this tier and tier 3: see <see cref="Select"/>.</para>
        /// </summary>
        BareNounWithSignal = 2,

        /// <summary>
        /// A bare location word ALONE ("what happens in the chapter", "איך מפצלים פרק"). It grounds - the
        /// ambient chapter's brief is preferred over the book-order fallback - but it does NOT escalate.
        /// The most generic phrasing is also the one most likely to be a product question, so it is the
        /// one tier whose cost is capped at ranking rather than at the raw-text budget.
        /// </summary>
        BareNounAlone = 3
    }

    /// <summary>One chapter's identity as the selector needs it. Deliberately not the EF entity: the
    /// selector must stay pure, and Order + Title is everything a key can match against.</summary>
    /// <param name="SceneTitles">The chapter's scene titles, EMPTY for the common case. Scenes are
    /// created only on demand (a user-triggered auto-split or a hand-added scene), so most chapters have
    /// none - see <see cref="Select"/>.</param>
    public sealed record ChapterRef(int Order, string? Title, IReadOnlyList<string> SceneTitles)
    {
        public ChapterRef(int order, string? title) : this(order, title, Array.Empty<string>()) { }
    }

    /// <summary>
    /// Extracts the chapter, character and dimension keys from <paramref name="question"/> and decides
    /// escalation.
    /// </summary>
    /// <param name="chapters">Every chapter of the book, in any order. Only Order/Title/scene titles are
    /// read.</param>
    /// <param name="register">The book's character register, ALREADY suppression-filtered by
    /// <c>CharacterRegisterMerge.ForAnalysis</c>, so a name the author marked "not a character" never
    /// grounds an answer. This method re-checks <see cref="CharacterRegisterEntry.IsCharacter"/> anyway.
    /// </param>
    /// <param name="ambientChapterOrder">The order of the chapter the author has OPEN on screen, or null
    /// when none is ("no chapter is open" is a state the client states explicitly). An order, not an id,
    /// because this class, the escalation set and every citation ref are order-keyed.
    /// <c>BookChatContextReader</c> reconciles the client's id against fresh chapter rows, so the CURRENT
    /// order arrives here, never the client's possibly stale one.</param>
    public static BookQuestionKeys Select(
        string? question,
        IReadOnlyList<ChapterRef> chapters,
        CharacterRegister? register,
        int? ambientChapterOrder = null)
    {
        if (string.IsNullOrWhiteSpace(question)) return BookQuestionKeys.Empty;

        var tokens = GuideSelector.Tokenize(question);
        var questionKeys = InflectionKeysOf(tokens);

        var orders = new SortedSet<int>();
        var validOrders = new HashSet<int>(chapters.Select(c => c.Order));

        // Chapters this question IDENTIFIED - by number, by a scene, or by a title only one chapter bears.
        // Everything in `orders` is grounded; only these are pinned down well enough to spend raw text on,
        // which is what lets a shared title be subtracted from the escalation set without also stripping a
        // chapter the same question named properly some other way.
        var identified = new HashSet<int>();
        void Identify(int order)
        {
            orders.Add(order);
            identified.Add(order);
        }

        // (1) Explicit chapter numbers, read off the RAW question (see the class doc). A number resolves to
        // ONE chapter, deterministically. Chapter.Order is 0-based; the author reads 1-based numbers.
        //   (a) A chapter whose TITLE names that number is that chapter, wherever it sits: "פרק 8" at
        //       order 7, a book whose numbering does not start at its first chapter, a single-chapter
        //       import titled "פרק 24" at order 0.
        //   (b) Otherwise the author is counting from 1: N means order N-1, the client's
        //       chapterDisplayNumber read backwards. Order N is only a fallback when N-1 is out of range
        //       (the "chapter 0" edge the tests pin). Do not keep it as a second candidate: no surface
        //       shows an author a 0-based number, so that ambiguity would be manufactured here.
        // Neither rule consults the other's result, so a (question, book) pair always resolves the same
        // way. Two chapters really titled "פרק 8" both ride, and the ambiguity is recorded for the note.
        var ambiguous = new List<ChapterReferenceAmbiguity>();
        var unresolvedNumbers = new SortedSet<int>();
        foreach (var number in ChapterNumbersIn(question).Distinct())
        {
            var titled = chapters
                .Where(c => TitleNamesChapterNumber(c.Title, number))
                .Select(c => c.Order)
                .Distinct()
                .OrderBy(o => o)
                .ToList();

            if (titled.Count > 0)
            {
                foreach (var order in titled) Identify(order);
                if (titled.Count > 1)
                    ambiguous.Add(new ChapterReferenceAmbiguity($"chapter {number}", titled, number));
                continue;
            }

            if (validOrders.Contains(number - 1)) Identify(number - 1);
            else if (validOrders.Contains(number)) Identify(number);

            // NEITHER resolved: the author named a chapter this book does not have. Recorded rather than
            // dropped, because an explicit reference that failed is still an explicit reference and must
            // not let the ambient chapter answer in its place (see UnresolvedChapterNumbers).
            else unresolvedNumbers.Add(number);
        }

        // (2) Distinctive title matches, and scene titles resolved to the PARENT chapter.
        //
        // A TITLE THAT NAMES MANY CHAPTERS NAMES NONE OF THEM. Grouping by the title STRING is what
        // separates the two cases, and they must not be confused: two DIFFERENT titles matching one
        // question ("compare The Arrival and Low Tide") is a two-chapter question and resolves to two
        // chapters, while ONE title borne by many chapters identifies nothing. A book whose chapters are
        // named for their POV character is the real instance - 32 chapters titled "רוני". This is the
        // number rule's twin, keyed on a title instead of a number.
        var byTitle = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
        foreach (var chapter in chapters)
        {
            if (MatchesTitle(chapter.Title, tokens, questionKeys))
            {
                var key = chapter.Title!.Trim();
                if (!byTitle.TryGetValue(key, out var sharing)) byTitle[key] = sharing = new List<int>();
                sharing.Add(chapter.Order);
            }

            foreach (var sceneTitle in chapter.SceneTitles)
            {
                if (MatchesTitle(sceneTitle, tokens, questionKeys)) Identify(chapter.Order);
            }
        }

        // Chapters reached ONLY through a title many chapters share. They still ground and rank - their
        // briefs are the best answer available to a question about "רוני" - but they must not spend the
        // raw-text budget, on the same terms as the ambient tier-3 rule below: the most generic reference
        // is the one whose cost is capped at ranking. Held separately and subtracted from the escalation
        // set AFTER it is built, so a chapter the question ALSO named by number or by a unique title keeps
        // its escalation.
        var sharedTitleOnly = new SortedSet<int>();
        foreach (var (title, sharing) in byTitle)
        {
            if (sharing.Count == 1)
            {
                Identify(sharing[0]);          // a title only one chapter bears IS an identification
                continue;
            }

            sharing.Sort();
            foreach (var order in sharing)
            {
                orders.Add(order);             // grounds and ranks, but is not an identification
                sharedTitleOnly.Add(order);
            }

            ambiguous.Add(new ChapterReferenceAmbiguity($"\"{title}\"", sharing));
        }

        var characters = ResolveCharacters(register, tokens, questionKeys);
        var dimensions = ResolveDimensions(tokens);

        var hasChapterWord = ContainsAnyWord(question, ChapterWords);
        var hasSceneWord = ContainsAnyWord(question, SceneWords);
        var positional = PositionalCue(tokens);
        var namesChapterByPosition = NamesAChapterByPosition(tokens);

        // Ambient resolution. EXPLICIT BEATS AMBIENT STRUCTURALLY, NOT BY SCORE: the ambient branch below is
        // unreachable once an explicit reference resolved, so "chapter 5" asked while chapter 3 is open
        // answers about 5 with no tie-break a ranking change could lose: the two never co-occur.
        // An explicit number that failed to resolve (UnresolvedChapterNumbers) blocks it
        // too: "chapter 40" on a 10-chapter book must not be answered about the open chapter.
        var hasAmbientLocationWord = ContainsAnyWord(question, AmbientLocationWords);
        var hasDeicticMarker = ContainsAnyWord(question, DeicticMarkers);

        // THE POSITIONAL PAIRING IS RESOLVED BEFORE THE AMBIENT KEY IS CONSULTED, AND OUTRANKS IT.
        // "Does Miriam appear in the FIRST chapter?" names a chapter as surely as a
        // number does - it just names it by position - so letting the open chapter answer instead would be
        // the same wrong-chapter answer explicit-beats-ambient exists to prevent. A positional word ALONE
        // still resolves nothing: it is a location cue, not a location.
        int? positionalPairTarget = null;
        if (orders.Count == 0 && characters.Count > 0 && positional.HasValue && chapters.Count > 0)
        {
            positionalPairTarget = positional.Value
                ? chapters.Min(c => c.Order)
                : chapters.Max(c => c.Order);
        }

        var ambientMatch = AmbientChapterMatch.None;
        int? ambientUsed = null;

        if (orders.Count == 0
            && unresolvedNumbers.Count == 0
            && positionalPairTarget == null
            && ambientChapterOrder is int ambient
            && validOrders.Contains(ambient))
        {
            // The three tiers, in order. Tier 1 and tier 2 escalate; tier 3 grounds only.
            //
            // A chapter ORDINAL ("מה קורה בפרק האחרון?") keeps the question out of tiers 2 AND 3: naming a
            // chapter by position is naming a chapter, so it blocks the substitution exactly as an
            // out-of-range number does and leaves the clarify free to fire. Blocking tier 2 alone is not
            // enough: the location word would fall through to tier 3 and still ground on the open chapter.
            // A deictic marker still wins ("is this the last chapter?"), because tier 1 is checked first.
            if (hasAmbientLocationWord && hasDeicticMarker)
            {
                ambientMatch = AmbientChapterMatch.Deictic;
            }
            else if (hasAmbientLocationWord && !namesChapterByPosition)
            {
                ambientMatch = characters.Count > 0 || dimensions.Count > 0
                    ? AmbientChapterMatch.BareNounWithSignal   // tier 2: another book-content signal
                    : AmbientChapterMatch.BareNounAlone;       // tier 3: bare noun, grounds without spending
            }

            if (ambientMatch != AmbientChapterMatch.None)
            {
                orders.Add(ambient);
                ambientUsed = ambient;
            }
        }

        // A question that names no location and carries no deictic marker never reaches any tier above,
        // so a chapter merely BEING open changes nothing about what is selected or what is spent. That is
        // the rule "the budget is spent only where the question earns it", held as a structural gate.
        var hasLocationCue = orders.Count > 0 || hasChapterWord || hasSceneWord || positional.HasValue;

        // Escalation: a NAMED chapter (number, title, or a scene resolved to its parent) earns its raw
        // text. A character name escalates only when paired with a location cue, and only to the chapter
        // that cue resolves to; "who is Sarah?" answers from the register and the briefs. The set starts as
        // ALL of `orders` (the tier 1-2 ambient chapter included): an order added there escalates unless removed below.
        //
        // A scene reference escalates its PARENT chapter, never the scene's own text: Scene carries
        // ContentSfdt and no plain-text column (Models/Scene.cs), so reading it would need a second
        // SFDT-to-text path. The excerpt selector narrows the wider window lexically.
        var escalation = new SortedSet<int>(orders);

        // A SHARED TITLE GROUNDS BUT DOES NOT SPEND, on the same terms as tier 3 below. "רוני" names
        // 32 chapters, so raw text for two of them is not an answer to the question - it is an answer
        // about two chapters chosen by sort order. Their briefs still ride and still rank, and the note
        // asks which one was meant. A chapter the question ALSO identified (by number, by a scene, or by a
        // title it alone bears) is exempt, which is what `identified` is for.
        foreach (var order in sharedTitleOnly)
        {
            if (!identified.Contains(order)) escalation.Remove(order);
        }

        // TIER 3 GROUNDS BUT DOES NOT SPEND. The bare singular location word alone is the highest-recall
        // and most product-question-prone trigger, so it keeps its place in `orders` (the ambient
        // chapter's brief is preferred over the book-order fallback) and is taken back out of the
        // escalation set before the raw-text budget can be committed to it.
        if (ambientMatch == AmbientChapterMatch.BareNounAlone && ambientUsed is int rankOnly)
            escalation.Remove(rankOnly);

        if (escalation.Count == 0 && positionalPairTarget is int positionalTarget)
            escalation.Add(positionalTarget);

        return new BookQuestionKeys(
            orders.ToList(), characters, dimensions, hasLocationCue, escalation.ToList())
        {
            AmbiguousChapterNumbers = ambiguous,
            UnresolvedChapterNumbers = unresolvedNumbers.ToList(),
            ChapterCount = chapters.Count,
            AmbientMatch = ambientMatch,
            AmbientChapterOrder = ambientUsed,
            // The escalation set is FINAL by this line (it is built, trimmed for tier 3, and topped up
            // with the positional pair above), so the clarify predicate can read it without moving
            // anything: no ordering changes, and escalation still runs before ranking.
            NeedsChapterClarification = NeedsClarification(
                orders.Count, escalation.Count, hasAmbientLocationWord, unresolvedNumbers.Count,
                chapters.Count)
        };
    }

    /// <summary>
    /// The one definition of the clarify condition. Show asks which chapter is meant only when nothing
    /// resolved and nothing escalated, the book has more than one chapter, and the question is
    /// chapter-shaped. Asking is a fallback, never a substitute for answering.
    /// <list type="bullet">
    /// <item>Chapter-shaped means a SINGULAR location word (<see cref="AmbientLocationWords"/>, so "כמה
    /// פרקים יש בספר" does not count) or an out-of-range explicit number ("chapter 40" on a 10-chapter
    /// book). A marker word alone does not count: "how do I export this?" names no location.</item>
    /// <item>The escalation count silences it too: the positional pair ("does Miriam appear in the first
    /// chapter?") carries a chapter's prose without entering <c>ChapterOrders</c>, and an answer built from
    /// that prose must not carry "which chapter?" chips.</item>
    /// <item>A book with at most one chapter never asks. Enforced here, not left to the client.</item>
    /// </list>
    /// </summary>
    /// <param name="escalatedChapterCount">Chapters whose RAW TEXT this question earned - the INTENT to
    /// escalate, which is the same thing <c>BookChatContextReader</c> keys its own budget on.</param>
    internal static bool NeedsClarification(
        int resolvedChapterCount, int escalatedChapterCount, bool hasAmbientLocationWord,
        int unresolvedNumberCount, int chapterCount)
        => resolvedChapterCount == 0
           && escalatedChapterCount == 0
           && chapterCount > 1
           && (hasAmbientLocationWord || unresolvedNumberCount > 0);

    /// <summary>
    /// Every number that follows (or immediately precedes) a chapter word in the raw question. Scanning
    /// the raw text is deliberate: the tokenizer drops single-character tokens, so "chapter 7" would
    /// otherwise lose its 7.
    /// </summary>
    internal static IReadOnlyList<int> ChapterNumbersIn(string question)
    {
        var found = new List<int>();

        for (var i = 0; i < question.Length; i++)
        {
            if (!IsWordStart(question, i)) continue;

            foreach (var word in ChapterWords)
            {
                if (!MatchesWordAt(question, i, word)) continue;

                // "chapter 7" / "פרק 7" - the number after the word.
                if (TryReadNumberNear(question, i + word.Length, forward: true, out var after)) found.Add(after);

                // "7 chapter" is not English, but "בפרק 7" already matched above and a leading number
                // ("3rd chapter") is worth catching too; reading BACKWARD costs one scan and no ambiguity.
                if (TryReadNumberNear(question, i - 1, forward: false, out var before)) found.Add(before);

                break;   // one chapter word, one match: "בפרק" must not also match "פרק"
            }
        }

        return found;
    }

    /// <summary>
    /// True when <paramref name="title"/> CLAIMS chapter number <paramref name="number"/> - "פרק 8",
    /// "Chapter 8", "פרק 1 - חזרה לנווה־חול", or a title that is nothing but the number.
    ///
    /// <para>It reads the title with <see cref="ChapterNumbersIn"/>, the scanner that reads the question,
    /// so "names chapter 8" means the same on both sides. It cannot go through <see cref="MatchesTitle"/>:
    /// <c>GuideSelector.Tokenize</c> drops single-character tokens, so "פרק 8" tokenizes to <c>{פרק}</c>,
    /// which <see cref="GenericTitleTokens"/> refuses as generic. A bare numeric title ("8") is what a
    /// manuscript with digit headings imports as; a year used as a title ("1948") can only match a question
    /// about chapter 1948.</para>
    /// </summary>
    internal static bool TitleNamesChapterNumber(string? title, int number)
    {
        if (string.IsNullOrWhiteSpace(title)) return false;

        var trimmed = title.Trim();
        if (int.TryParse(trimmed, out var bare) && bare == number) return true;

        return ChapterNumbersIn(trimmed).Contains(number);
    }

    /// <summary>
    /// True when <paramref name="title"/> names a chapter number AT ALL: a title that is nothing but
    /// digits, or a chapter word with a number near it. It answers "has the author already numbered this
    /// chapter", which a renderer asks before appending a chapter's position to its title. Do not answer
    /// that with <see cref="TitleNamesChapterNumber"/> and the chapter's own position: a bare-digit title
    /// that differs from its position ("24" on a single-chapter re-import) then gets the position appended,
    /// <c>המחבר קורא לפרק הזה: 24 (פרק 1)</c>, on the chapter retrieved because the author called it 24.
    ///
    /// <para>The bare branch carries <see cref="TryReadNumberNear"/>'s 0..9999 clamp, so it accepts only
    /// numbers <see cref="ChapterNumbersIn"/> could produce: <c>-5</c>, <c>99999</c> or a date heading
    /// (<c>20260815</c>) is not "the author numbered this chapter". An in-range year (<c>1948</c>) still
    /// reads as a chapter number; telling them apart needs the chapter count, which this does not take.</para>
    /// </summary>
    internal static bool TitleNamesAnyChapterNumber(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return false;

        var trimmed = title.Trim();
        if (int.TryParse(trimmed, out var bare) && bare is >= 0 and <= 9999) return true;

        return ChapterNumbersIn(trimmed).Count > 0;
    }

    /// <summary>
    /// True when <paramref name="title"/> is DISTINCTIVE (it carries at least one token that is not a
    /// generic structural word) and every one of its tokens is present in the question, exactly or by
    /// Hebrew inflection.
    ///
    /// <para>Requiring ALL of the title's tokens, not some, is what keeps this from selecting half the
    /// book: a two-word question sharing one word with a six-word title is not a chapter reference.</para>
    /// </summary>
    internal static bool MatchesTitle(
        string? title, IReadOnlySet<string> questionTokens, IReadOnlySet<string> questionKeys)
    {
        if (string.IsNullOrWhiteSpace(title)) return false;

        var titleTokens = GuideSelector.Tokenize(title);
        if (titleTokens.Count == 0) return false;

        var distinctive = false;
        foreach (var token in titleTokens)
        {
            if (!GenericTitleTokens.Contains(token)) distinctive = true;

            if (questionTokens.Contains(token)) continue;
            if (GuideSelector.MatchesByInflection(token, questionKeys)) continue;

            return false;
        }

        return distinctive;
    }

    /// <summary>
    /// The canonical names of register entries the question named, by name or by alias, in REGISTER
    /// order. Suppressed entries (<c>IsCharacter == false</c>) are excluded from matching entirely: the
    /// author already said "this is not a character", so the name must not even partially ground an
    /// answer.
    /// </summary>
    internal static IReadOnlyList<string> ResolveCharacters(
        CharacterRegister? register, IReadOnlySet<string> questionTokens, IReadOnlySet<string> questionKeys)
    {
        if (register == null || register.Characters.Count == 0 || questionTokens.Count == 0)
            return Array.Empty<string>();

        var matched = new List<string>();

        foreach (var entry in register.Characters)
        {
            if (!entry.IsCharacter) continue;                       // suppressed by the author
            if (string.IsNullOrWhiteSpace(entry.Name)) continue;

            if (NameMatches(entry.Name, questionTokens, questionKeys)
                || entry.Aliases.Any(a => NameMatches(a, questionTokens, questionKeys)))
            {
                matched.Add(entry.Name);
            }
        }

        return matched;
    }

    /// <summary>
    /// A name matches when EVERY token of it appears in the question (a two-word name needs both words,
    /// so "Sarah Cohen" is not matched by a question about a different Sarah... and IS matched by a
    /// question naming her in full). Single-token names match on that token alone.
    /// </summary>
    private static bool NameMatches(
        string? name, IReadOnlySet<string> questionTokens, IReadOnlySet<string> questionKeys)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;

        var nameTokens = GuideSelector.Tokenize(name);
        if (nameTokens.Count == 0) return false;

        foreach (var token in nameTokens)
        {
            if (questionTokens.Contains(token)) continue;
            if (GuideSelector.MatchesByInflection(token, questionKeys)) continue;
            return false;
        }

        return true;
    }

    /// <summary>
    /// The canonical dimension slugs the question named, in <see cref="BookReviewService.Dimensions"/>
    /// declaration order so the result is stable regardless of word order in the question.
    /// </summary>
    internal static IReadOnlyList<string> ResolveDimensions(IReadOnlySet<string> questionTokens)
    {
        if (questionTokens.Count == 0) return Array.Empty<string>();

        var matched = new List<string>();

        foreach (var canonical in BookReviewService.Dimensions)
        {
            var entry = DimensionVocabulary.FirstOrDefault(d => d.Canonical == canonical);
            if (entry.Surfaces == null) continue;

            if (entry.Surfaces.Any(questionTokens.Contains)) matched.Add(canonical);
        }

        return matched;
    }

    /// <summary>
    /// The surface forms of one canonical dimension slug, in BOTH languages, or just the slug itself for
    /// a canonical this vocabulary does not carry.
    ///
    /// <para>Use it when a canonical slug is compared against CONTENT: a chapter brief's
    /// <c>ThematicMarkers</c> are model-written prose in the BOOK's language, so the slug alone never
    /// matches a Hebrew book (<c>"קצב".Contains("pacing")</c> is false). A comparison against a KEY stays
    /// slug to slug: a finding's <c>Dimension</c> is the canonical slug the review stamped, so do not
    /// switch that one to surfaces.</para>
    /// </summary>
    internal static IReadOnlyList<string> SurfacesOf(string canonical)
    {
        var entry = DimensionVocabulary.FirstOrDefault(d => d.Canonical == canonical);
        return entry.Surfaces ?? new[] { canonical };
    }

    /// <summary>
    /// Whether a chapter brief's thematic marker NAMES <paramref name="canonical"/>, matched as WHOLE
    /// TOKENS and never as a substring.
    ///
    /// <para>The vocabulary carries short stems (<c>pace</c>, <c>cast</c>, <c>tone</c>, <c>consistent</c>)
    /// and a marker is manuscript prose, so a substring match hits <c>space</c>, <c>outcast</c>,
    /// <c>stone</c>, <c>inconsistent</c>. One false hit keys that brief, and <c>RankChapterBriefs</c> then
    /// drops every chapter that keyed nothing. Tokens match the way <see cref="ResolveDimensions"/> reads
    /// the question; Hebrew inflection goes through <see cref="GuideSelector.InflectionKeys"/>, so
    /// <c>הקצב</c> still names <c>pacing</c>.</para>
    /// </summary>
    internal static bool MarkerNamesDimension(string? marker, string canonical)
    {
        if (string.IsNullOrWhiteSpace(marker)) return false;

        var tokens = GuideSelector.Tokenize(marker);
        if (tokens.Count == 0) return false;

        var keys = InflectionKeysOf(tokens);

        foreach (var surface in SurfacesOf(canonical))
        {
            if (tokens.Contains(surface)) return true;
            if (GuideSelector.MatchesByInflection(surface, keys)) return true;
        }

        return false;
    }

    /// <summary>The positional cue the question carries, if any: true = start of the book, false = end.
    /// Null when it names no position. The FIRST cue in vocabulary order wins, so a question carrying
    /// both is resolved deterministically rather than by word order.</summary>
    internal static bool? PositionalCue(IReadOnlySet<string> questionTokens)
    {
        foreach (var (word, isStart) in PositionalWords)
        {
            if (questionTokens.Contains(word)) return isStart;
        }

        return null;
    }

    /// <summary>
    /// True when the question names a chapter BY POSITION ("the first chapter", "בפרק האחרון") rather than
    /// a place inside one ("how does the chapter end"). Token-matched, exactly as
    /// <see cref="PositionalCue"/> reads the same question, so the two cannot disagree about what the
    /// question said - only about what it means. See <see cref="ChapterOrdinalWords"/> for why the
    /// vocabulary is the narrow half.
    /// </summary>
    internal static bool NamesAChapterByPosition(IReadOnlySet<string> questionTokens)
        => ChapterOrdinalWords.Any(questionTokens.Contains);

    private static IReadOnlySet<string> InflectionKeysOf(IReadOnlySet<string> tokens)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var token in tokens)
        {
            foreach (var key in GuideSelector.InflectionKeys(token)) keys.Add(key);
        }

        return keys;
    }

    /// <summary>
    /// Whole-word scan of <paramref name="text"/> for any of <paramref name="words"/>, case-insensitive
    /// on both scripts. INTERNAL so <see cref="ProductChatRouter"/> matches its lexicons with
    /// the SAME matcher this class matches its own with: the whole-word rule (see
    /// <see cref="MatchesWordAt"/>) is what stops "ch" matching inside "chapter" and "פרק" inside
    /// "פרקליט", and a router that reimplemented it would reimplement it slightly differently.
    /// </summary>
    internal static bool ContainsAnyWord(string text, IReadOnlyList<string> words)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (!IsWordStart(text, i)) continue;

            foreach (var word in words)
            {
                if (MatchesWordAt(text, i, word)) return true;
            }
        }

        return false;
    }

    private static bool IsWordStart(string text, int index)
        => index == 0 || !char.IsLetterOrDigit(text[index - 1]);

    /// <summary>Case-insensitive whole-word match of <paramref name="word"/> at
    /// <paramref name="index"/>. Whole-word on BOTH sides, so "ch" does not match inside "chapter"
    /// and "פרק" does not match inside "פרקליט".</summary>
    private static bool MatchesWordAt(string text, int index, string word)
    {
        if (index + word.Length > text.Length) return false;

        for (var i = 0; i < word.Length; i++)
        {
            if (char.ToLowerInvariant(text[index + i]) != char.ToLowerInvariant(word[i])) return false;
        }

        var after = index + word.Length;

        // A trailing '.' ("ch.") is scaffolding, not a letter, so it does not break the word boundary.
        return after >= text.Length || !char.IsLetter(text[after]);
    }

    /// <summary>
    /// Reads the first integer within a few characters of <paramref name="from"/>, skipping only
    /// separators (space, punctuation) - never letters, so "chapter about Sarah 3" does not read the 3.
    /// </summary>
    private static bool TryReadNumberNear(string text, int from, bool forward, out int value)
    {
        value = 0;
        const int maxSkip = 3;

        var i = from;
        var skipped = 0;
        while (i >= 0 && i < text.Length && !char.IsDigit(text[i]))
        {
            if (char.IsLetter(text[i])) return false;
            if (++skipped > maxSkip) return false;
            i += forward ? 1 : -1;
        }

        if (i < 0 || i >= text.Length) return false;

        // Walk to the START of the digit run either way, then read it forward.
        var start = i;
        while (start > 0 && char.IsDigit(text[start - 1])) start--;

        var end = start;
        while (end < text.Length && char.IsDigit(text[end])) end++;

        // A number a book could not plausibly have is not a chapter reference (a year, an ISBN).
        return int.TryParse(text.AsSpan(start, end - start), out value) && value is >= 0 and <= 9999;
    }
}
