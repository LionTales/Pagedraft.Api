using System.Text;
using Pagedraft.Api.Models;
using Pagedraft.Api.Services.Analysis;

namespace Pagedraft.Api.Services.Chat;

/// <summary>
/// PURE rendering of retrieved book artifacts into the delimited, TYPED blocks the prompt carries.
///
/// <para>Every block opens with a header naming its citation ref verbatim (<c>chapter-brief:7</c>,
/// <c>finding:&lt;guid&gt;</c>, <c>status:review</c>), so the model cites by copying a string it can see
/// and <c>ProductChatCitations</c> round-trips it to the block. The whole-chapter vs excerpt labels are
/// constants here, not prose at a call site: <c>[CHAPTER 7, whole chapter]</c> licenses a chapter-scoped
/// assertion, <c>[CHAPTER 7 EXCERPT, not the whole chapter]</c> keeps the partial-coverage shape, and a
/// wrong label reopens fabrication.</para>
///
/// <para>Never rendered: model ids (<c>BuiltWithModel</c>/<c>ActiveModel</c>), the same boundary as the
/// controller mappers' "only the VERDICT crosses the wire"; and the build-time-only review fields
/// (<c>WindowCount</c>, <c>RanSynthesis</c>, <c>RanContinuityReduce</c>, <c>FailedWindows</c>), which the
/// STATUS probe reports as 0/false, so rendering them would be a wrong status assertion. Measured prompt
/// attempts behind these blocks: <c>docs/PRODUCT_CHAT_PROMPT_ATTEMPTS.md</c>.</para>
/// </summary>
public static class BookArtifactBlocks
{
    // Labels. ASCII and language-independent so a test can assert on them. The [BOOK] section marker is
    // ProductChatPrompt's BookMarker, which emits the section; do not declare a second constant for it
    // here, or the emitter and the parser of the delimiter drift apart.

    /// <summary>
    /// {0} is the RAW 0-based <c>Chapter.Order</c>, the same number the ref in the header above it carries.
    /// Every place the prompt names a chapter as DATA (label, ref, brief heading, history line) carries that
    /// one number. Do not render the author's number in this label: two UNLABELLED numbers for one chapter
    /// is the defect. The author's 1-based number is rendered separately and labelled as theirs, by
    /// <see cref="AuthorFacingChapterName"/> and by the notes (<see cref="ChapterNumberNote"/>,
    /// <see cref="OutOfRangeChapterNote"/>), so one turn can carry both conventions on purpose.
    ///
    /// <para>Two chapters both titled "פרק 8" carry the SAME author-facing name line, so on that turn the
    /// note's positions are the only thing in the section that tells them apart: its wording must keep
    /// them.</para>
    /// </summary>
    internal const string WholeChapterLabelFormat = "[CHAPTER {0}, whole chapter]";

    /// <inheritdoc cref="WholeChapterLabelFormat"/>
    internal const string ExcerptLabelFormat = "[CHAPTER {0} EXCERPT, not the whole chapter]";

    /// <summary>
    /// THE AUTHOR'S NUMBER FOR A WIRE ORDER. The one place on the server that adds the one, mirroring the
    /// client's single <c>chapterDisplayNumber</c> (<c>core/utils/chapter-number.ts</c>). Pinned against it
    /// by <c>ProductChatChapterNumberingTests.TheWireRefAndTheAuthorsNumber_AgreeAcrossTheStack</c>.
    /// </summary>
    internal static int AuthorsChapterNumber(int order) => order + 1;

    /// <summary>
    /// THE AUTHOR-FACING WAY TO SAY "chapter N", IN THE ANSWER'S LANGUAGE. One renderer, shared by
    /// <see cref="AuthorFacingChapterName"/> and by the ambiguity note, because both put this fragment
    /// into a sentence the author reads and a second copy is how the two drift apart.
    ///
    /// <para><paramref name="number"/> is ALREADY the author's number - <see cref="AuthorsChapterNumber"/>
    /// for a wire order, or the number the author themselves wrote in the question. This method does no
    /// arithmetic, deliberately: the two callers reach the author's number by different routes and a
    /// silent +1 here would double-count one of them.</para>
    /// </summary>
    internal static string AuthorsChapterLabel(string language, int number)
        => ChatLanguage.IsHebrew(language) ? $"פרק {number}" : $"chapter {number}";

    /// <summary>
    /// The finished, author-facing name of one chapter, rendered on every chapter-scoped block
    /// (<see cref="ChapterText"/>, <see cref="ChapterBrief"/>, <see cref="AuthorSummary"/>) so the model
    /// names a chapter by COPYING it. The +1 happens here because the model reproduces a worked example
    /// instead of applying +1; never move it back into the grounding clause as a rule. It renumbers
    /// nothing: the refs (<c>chapter-text:0</c>) and the whole/excerpt labels keep the raw order, and each
    /// of the two numbers is LABELLED as what it is. The title rides because it is what the author
    /// recognises; an untitled chapter renders the number alone.
    ///
    /// <para>Written in the ANSWER's language, unlike the machine-facing labels and refs around it; do not
    /// "tidy" it back to English: a copied English frame leaves Latin "chapter N" inside Hebrew prose.
    /// The answer's language (<c>ChatLanguage.Detect(question, request.Language)</c>) also picks the
    /// grounding clause that points at this line. Never the book's:
    /// <c>BaselineLanguageResolver.Normalize(book.Language)</c> is a retrieval key that resolves blank to
    /// Hebrew. Required, not defaulted, so a new caller cannot ship the English frame silently.
    /// Measurements: <c>docs/PRODUCT_CHAT_PROMPT_ATTEMPTS.md</c>.</para>
    /// </summary>
    internal static string AuthorFacingChapterName(string language, int order, string? title)
    {
        var number = AuthorsChapterNumber(order);
        var hebrew = ChatLanguage.IsHebrew(language);

        var frame = hebrew ? "המחבר קורא לפרק הזה: " : "the author calls this chapter: ";
        var authorsNumber = AuthorsChapterLabel(language, number);

        if (string.IsNullOrWhiteSpace(title)) return frame + authorsNumber;

        // A TITLE THAT ALREADY NAMES A CHAPTER NUMBER IS RENDERED ALONE. The title is what resolves the
        // author's question, so appending the position would hand the model a second number for that
        // chapter ("פרק 24 (פרק 1)") in the one string it copies. Ask "has the author numbered this chapter
        // at all" (BookArtifactSelector.TitleNamesAnyChapterNumber), not "does the title name this
        // position", or a bare "24" on a single-chapter re-import renders "24 (פרק 1)". A prose title keeps
        // the position: "האי הנעלם (פרק 5)" is a name plus the number the author counts by.
        var trimmed = title.Trim();
        return BookArtifactSelector.TitleNamesAnyChapterNumber(trimmed)
            ? frame + trimmed
            : $"{frame}{trimmed} ({authorsNumber})";
    }

    /// <summary>
    /// The BookBrief size cap, reused from <see cref="AiOptions.BookReviewWindowBriefMaxTokens"/> rather
    /// than invented (one BookBrief-size budget, not two that can drift). The DEFAULT is
    /// named here only for the case where no options instance is available; live callers pass the
    /// configured value.
    /// </summary>
    public const int DefaultBookBriefMaxTokens = 800;

    private static string Header(string reference, string? label = null)
        => label == null
            ? $"=== ARTIFACT ref={reference} ===\n"
            : $"=== ARTIFACT ref={reference} {label} ===\n";

    /// <summary>
    /// The note for a reference that names more than one chapter of this book
    /// (<see cref="BookArtifactSelector.ChapterReferenceAmbiguity"/>): one number on two chapters, or one
    /// title on many. Without it the model answers one candidate and never says it chose.
    ///
    /// <para>Computed from the blocks that SURVIVED the trim, not from the selector's intent: a reference
    /// with fewer than two candidates in the prompt is not ambiguous in anything the model can see, so it
    /// produces nothing and the ordinary chapter answer never acquires a hedge.</para>
    ///
    /// <para>Written in the ANSWER's language (see <see cref="BookSectionNote"/>), with the AUTHOR's
    /// 1-based chapter numbers, because the grounding clause tells the model to carry the note into the
    /// answer and calls the refs' 0-based numbers internal. Up to
    /// <see cref="MaxNamedAmbiguityCandidates"/> positions are named, then an overflow tail. The labels,
    /// refs and headings beside it keep the wire's 0-based orders.</para>
    /// </summary>
    /// <param name="language">The ANSWER's language (<c>ChatLanguage.Detect</c>), never the book's; see
    /// <see cref="BookSectionNote"/>. Required rather than defaulted, for the reason
    /// <see cref="AuthorFacingChapterName"/> gives.</param>
    /// <param name="ambiguousChapterNumbers">References the question made that name more than one chapter
    /// of this book, with their candidates, from <c>BookQuestionKeys.AmbiguousChapterNumbers</c>.</param>
    /// <param name="blocks">The blocks that survived composition.</param>
    public static string? ChapterNumberNote(
        string language,
        IReadOnlyList<BookArtifactSelector.ChapterReferenceAmbiguity>? ambiguousChapterNumbers,
        IReadOnlyList<BookArtifactBlock>? blocks)
    {
        var hebrew = ChatLanguage.IsHebrew(language);

        if (ambiguousChapterNumbers == null || ambiguousChapterNumbers.Count == 0) return null;
        if (blocks == null || blocks.Count == 0) return null;

        var carried = new HashSet<int>();
        foreach (var reference in blocks.SelectMany(b => b.References))
        {
            if (TryChapterOrderOf(reference, out var order)) carried.Add(order);
        }

        var parts = new List<string>();
        foreach (var ambiguity in ambiguousChapterNumbers.OrderBy(a => a.Reference, StringComparer.Ordinal))
        {
            // Only the candidates that really rode, and only while at least two of them did: one surviving
            // candidate is not an ambiguity the model can see, so it must not acquire a hedge.
            var rode = ambiguity.CandidateOrders.Where(carried.Contains).OrderBy(o => o).ToList();
            if (rode.Count < 2) continue;

            // THE POSITION IS WHAT SEPARATES THEM, because their names do not: these chapters are
            // ambiguous precisely because they are called the same thing. So the note hands the model the
            // one distinguishing fact, in the author's own counting.
            //
            // AND THE LIST IS CAPPED, because a book whose chapters are named for their POV character has
            // 32 of them under one name: an unbounded list would spend the note's whole budget teaching
            // the model a sequence it cannot use.
            var shown = rode.Take(MaxNamedAmbiguityCandidates).Select(o => AuthorsChapterNumber(o).ToString()).ToList();
            var positions = JoinWithFinalAnd(language, shown);
            var overflow = rode.Count - MaxNamedAmbiguityCandidates;
            // Comma before "and" here, unlike the list's own final "and", is what keeps the tail from
            // reading as one more list item: "1, 2, 3, 4 and 5 and 3 more" lets "5 and 3" be misparsed as
            // a pair.
            //
            // AND THE TAIL AGREES WITH ITS OWN NUMBER. N == 1 is what a real collision produces (six
            // chapters share a title, the cap shows five), so a fixed ", and N others" / ", ועוד N אחרים"
            // would read "and 1 others". Hebrew also wants the NOUN after a bare numeral ("ועוד 3 פרקים").
            var tail = overflow <= 0
                ? string.Empty
                : hebrew
                    ? (overflow == 1 ? ", ועוד פרק אחד" : $", ועוד {overflow} פרקים")
                    : $", and {overflow} more";

            // THE REFERENCE IS RE-RENDERED FOR A NUMBER AND LEFT ALONE FOR A TITLE. The selector
            // records a number ambiguity as the English literal "chapter 5" whatever language the turn is
            // in, so quoting it raw here would put a Latin fragment in the middle of a Hebrew sentence.
            // A TITLE is data: it is already in the book's own language and re-rendering it
            // would be inventing, so it rides exactly as the selector resolved it.
            var reference = ambiguity.ChapterNumber is int number
                ? AuthorsChapterLabel(language, number)
                : ambiguity.Reference;

            // The note tells the model to ANSWER AND DISCLOSE, not to ask instead of answering: the candidates
            // resolved and their briefs rode, the section's standing instruction is to answer from them, and
            // a bare "ask" loses to that content. Do not turn it back into a demand to ask. Stating the
            // TOTAL is what keeps the answer from reading as complete, and only this note has it: the
            // chapters that did not ride are what the prompt is missing. Measured in
            // docs/PRODUCT_CHAT_PROMPT_ATTEMPTS.md.
            var total = ambiguity.CandidateOrders.Count;

            parts.Add(hebrew
                ? $"{total} פרקים בספר הזה נקראים {reference}, והתקצירים שלמטה מכסים {rode.Count} מהם " +
                  $"(פרקים {positions}{tail}); ענה מתוכם, אמור על אילו פרקים אתה מדבר ושיש בספר פרקים " +
                  "נוספים באותו שם, והצע לצמצם לפרק אחד"
                : $"{total} chapters of this book are named {reference}, and the briefs below cover " +
                  $"{rode.Count} of them (chapters {positions}{tail}); answer from those, say which " +
                  "chapters you are describing and that other chapters share the name, and offer to " +
                  "narrow to one");
        }

        return parts.Count == 0 ? null : string.Join("; ", parts) + ".";
    }

    /// <summary>An ordinary list join ("5 and 6", "5, 6 and 7"; he: "5 ו-6", "5, 6 ו-7"): commas with a
    /// single final conjunction, so a long list has a visible end. Two items stay exactly "a and b", the
    /// two-candidate case tests assert byte for byte.</summary>
    private static string JoinWithFinalAnd(string language, IReadOnlyList<string> items)
    {
        // "ו-" and not " ו " : Hebrew prefixes the conjunction to the word, and before a NUMERAL the maqaf
        // is what keeps "ו6" from being read as one token.
        var and = ChatLanguage.IsHebrew(language) ? " ו-" : " and ";
        if (items.Count <= 2) return string.Join(and, items);
        return string.Join(", ", items.Take(items.Count - 1)) + and + items[^1];
    }

    /// <summary>How many candidate chapters an ambiguity note names before it summarises the rest. Five is
    /// enough for every numbering collision a real manuscript produces and short enough that the 32-way
    /// shared-title case stays a sentence.</summary>
    private const int MaxNamedAmbiguityCandidates = 5;

    /// <summary>
    /// The note the BOOK section carries when the question was about a chapter and NO chapter resolved.
    /// The rule for what the model does with a note is in both languages in
    /// <c>ProductChatPromptBlocks.BookGroundingEn</c>/<c>He</c>. Written in the answer's language like
    /// the other notes (see <see cref="BookSectionNote"/>), although it carries no book data: a channel
    /// with two language policies is how adjacent layers ship opposite rules on one construct.
    /// </summary>
    internal static string NoChapterIdentifiedNote(string language)
        => ChatLanguage.IsHebrew(language)
            ? "השאלה נוגעת לפרק ולא זוהה אף פרק: לא צוין פרק ואין פרק פתוח."
            : "the question is about a chapter and no chapter was identified: none was named and none is open.";

    /// <summary>
    /// The clarify note for a chapter the author DID name and the book does not have ("פרק 40" on a
    /// 32-chapter book). Separate from <see cref="NoChapterIdentifiedNote"/>, whose "none was named" would
    /// contradict the question and set the model arguing with its author. Naming the number that missed
    /// and the book's 1-based range lets the ask be specific.
    /// </summary>
    /// <param name="language">The ANSWER's language; see <see cref="BookSectionNote"/>.</param>
    /// <param name="chapterCount">The book's chapter count, assumed &gt; 1: the only production caller is
    /// <see cref="BookSectionNote"/>, gated on <c>NeedsChapterClarification</c>, which
    /// <see cref="BookArtifactSelector.NeedsClarification"/> sets only when <c>chapterCount &gt; 1</c>. A
    /// hand-built <c>BookQuestionKeys</c> with a lower count is out of contract.</param>
    internal static string OutOfRangeChapterNote(
        string language, IReadOnlyList<int> unresolvedNumbers, int chapterCount)
    {
        var hebrew = ChatLanguage.IsHebrew(language);

        // THE SAME JOIN AS THE AMBIGUITY NOTE'S. A flat " and "-chain reads as a broken list, and a
        // question naming three missed chapters ("in chapter 40, in chapter 41 and in chapter 42",
        // three chapter WORDS, so three numbers) reaches it: "chapters 40 and 41 and 42". Two numbers render
        // byte-identically either way.
        var named = JoinWithFinalAnd(
            language, unresolvedNumbers.OrderBy(n => n).Select(n => n.ToString()).ToList());

        // AND THE NOUN AGREES WITH THE LIST. The joined string is one or many numbers, so a fixed singular
        // would give "את פרק 40 ו-41" / "chapter 40 and 41". Branch on the COUNT, not on the joined text:
        // re-reading a flattened list for a separator derives what the caller already knows. Hebrew agrees
        // its relative clause too ("שאינם קיימים"); English's "which this book does not have" is
        // number-neutral.
        var many = unresolvedNumbers.Count > 1;

        // The Hebrew ask is impersonal ("התכוונו"), which does not gender the author as "הוא מתכוון" would,
        // and asks "לאיזה" because a chapter is not a person ("למי").
        return hebrew
            ? $"השאלה מציינת את {(many ? "פרקים" : "פרק")} {named}, " +
              $"{(many ? "שאינם קיימים" : "שאינו קיים")} בספר הזה (פרקי הספר הזה ממוספרים מ-1 עד " +
              $"{chapterCount}); אמור זאת ושאל לאיזה פרק התכוונו."
            : $"the question names {(many ? "chapters" : "chapter")} {named}, which this book does not " +
              $"have (this book's chapters are numbered 1 to {chapterCount}); say so and ask which " +
              "chapter was meant.";
    }

    /// <summary>
    /// The ONE note line the BOOK section carries, whichever note applies. It takes the whole selection,
    /// so a note about what the question resolved to is never assembled from fields a call site picked.
    ///
    /// <para>The notes share a channel because they are disjoint: every ambiguity candidate is already in
    /// <c>ChapterOrders</c>, and <c>NeedsChapterClarification</c> requires <c>ChapterOrders</c> to be empty,
    /// so the model is never handed two notes to arbitrate. The two clarify notes split on
    /// <c>UnresolvedChapterNumbers</c> being empty or not.</para>
    ///
    /// <para>Every note is written in the ANSWER's language, like <see cref="AuthorFacingChapterName"/>.
    /// The grounding clause says a note "belongs in the answer", so the model relays its facts to the
    /// author, and relaying English into a Hebrew answer is a translation the model is asked to derive and
    /// gets wrong. Never the book's language: <c>BaselineLanguageResolver.Normalize(book.Language)</c> is a
    /// retrieval key that resolves blank to Hebrew. The value comes from <c>ProductChatBudget.Compose</c>,
    /// the same one that picks the grounding clause. No gate has measured the leak rate of these
    /// strings.</para>
    /// </summary>
    /// <param name="language">The ANSWER's language (<c>ChatLanguage.Detect</c>), first for the same
    /// reason it is first on the three chapter-scoped producers.</param>
    public static string? BookSectionNote(
        string language,
        BookArtifactSelector.BookQuestionKeys? keys,
        IReadOnlyList<BookArtifactBlock>? blocks)
    {
        if (keys == null) return null;

        if (keys.NeedsChapterClarification)
        {
            return keys.UnresolvedChapterNumbers.Count > 0
                ? OutOfRangeChapterNote(language, keys.UnresolvedChapterNumbers, keys.ChapterCount)
                : NoChapterIdentifiedNote(language);
        }

        return ChapterNumberNote(language, keys.AmbiguousChapterNumbers, blocks);
    }

    /// <summary>The chapter order a chapter-scoped ref names, for the three chapter-keyed vocabularies.
    /// False for <c>register</c>, <c>status:review</c>, a finding guid and anything else.</summary>
    private static bool TryChapterOrderOf(string reference, out int order)
    {
        order = 0;
        if (string.IsNullOrEmpty(reference)) return false;

        var colon = reference.IndexOf(':');
        if (colon <= 0) return false;

        var prefix = reference[..colon];
        var isChapterRef =
            string.Equals(prefix, BookArtifactRefs.ChapterBriefPrefix, StringComparison.OrdinalIgnoreCase)
            || string.Equals(prefix, BookArtifactRefs.ChapterSummaryPrefix, StringComparison.OrdinalIgnoreCase)
            || string.Equals(prefix, BookArtifactRefs.ChapterTextPrefix, StringComparison.OrdinalIgnoreCase);

        return isChapterRef && int.TryParse(reference.AsSpan(colon + 1), out order);
    }

    /// <summary>
    /// The book-level brief, trimmed to <paramref name="maxTokens"/> under the SHARED estimator.
    ///
    /// <para>The RENDER is <see cref="BookContextAssembler.FormatBookBrief"/>, verbatim. The TRIM of
    /// <c>BookContextAssembler.FormatBookBriefTrimmed</c> is not reused: it sizes itself with the
    /// assembler's single-rate-per-blob estimator, and the whole composed chat prompt must be measured by
    /// ONE rule. The trim POLICY is the same: the cheap metadata lines are never touched, and the synopsis
    /// is the first thing sacrificed.</para>
    /// </summary>
    public static BookArtifactBlock? BookBrief(BookBrief? brief, string? bookTitle, int maxTokens)
    {
        if (brief == null) return null;

        var full = BookContextAssembler.FormatBookBrief(brief).Trim();

        // "Book title", not "Title": a bare "Title:" in a section that also carries chapter titles does not
        // say whose title it is. Chat-only: the shared FormatBookBrief above renders no title line.
        var title = string.IsNullOrWhiteSpace(bookTitle) ? string.Empty : $"Book title: {bookTitle}\n";
        var body = title + full;

        if (body.Length == 0) return null;

        if (ProductChatBudget.EstimateTokens(body) > maxTokens)
            body = TrimBookBrief(brief, title, maxTokens);

        // Kind Status is NOT used here: the book brief has its own tier, one rung below the statuses.
        return new BookArtifactBlock(
            BookArtifactKind.BookBrief,
            new[] { BookArtifactRefs.BookBrief },
            Header(BookArtifactRefs.BookBrief) + body,
            Rank: 0);
    }

    /// <summary>Metadata head always; then themes; then as much synopsis as fits. Same sacrifice order
    /// as the windowed review's trim, measured with the chat's estimator.</summary>
    private static string TrimBookBrief(BookBrief b, string title, int maxTokens)
    {
        var head = new StringBuilder(title);
        if (b.Genre != null) head.AppendLine($"Genre: {b.Genre}{(b.SubGenre != null ? $" / {b.SubGenre}" : "")}");
        if (b.TargetAudience != null) head.AppendLine($"Audience: {b.TargetAudience}");
        if (b.LiteratureLevel.HasValue) head.AppendLine($"Literature level: {b.LiteratureLevel}/10");

        var used = ProductChatBudget.EstimateTokens(head.ToString());

        if (b.Themes.Count > 0)
        {
            var kept = new List<string>();
            foreach (var theme in b.Themes)
            {
                var candidate = $"Themes: {string.Join(", ", kept.Append(theme))}\n";
                if (kept.Count > 0 && used + ProductChatBudget.EstimateTokens(candidate) > maxTokens) break;
                kept.Add(theme);
            }

            if (kept.Count > 0)
            {
                var line = $"Themes: {string.Join(", ", kept)}\n";
                head.Append(line);
                used += ProductChatBudget.EstimateTokens(line);
            }
        }

        if (!string.IsNullOrWhiteSpace(b.Synopsis))
        {
            var remaining = maxTokens - used - ProductChatBudget.EstimateTokens("Synopsis: \n");
            if (remaining > 0)
            {
                // The chat estimator is script-aware, so invert it conservatively at the HEBREW rate:
                // assuming the denser script cannot under-cut the cap on Latin text.
                var maxChars = Math.Max(0, (int)(remaining * ProductChatBudget.HebrewCharsPerToken) - 1);
                var synopsis = b.Synopsis!.Length > maxChars
                    ? b.Synopsis[..maxChars].TrimEnd() + "…"
                    : b.Synopsis;
                head.Append($"Synopsis: {synopsis}\n");
            }
        }

        return head.ToString().TrimEnd();
    }

    /// <summary>
    /// One chapter's STRUCTURED brief, rendered through the SAME
    /// <see cref="BookContextAssembler.FormatChapterBrief"/> the whole-book review reads, so an answer
    /// grounded in a brief can never describe it differently than the finding the author is also looking at.
    ///
    /// <para>When the author edited the flat summary, it rides in the SAME block under its own
    /// <c>chapter-summary:&lt;order&gt;</c> ref, labelled as the author's own words: two citable artifacts,
    /// not a silent override. One block, so a trim can never keep one and drop the other.</para>
    /// </summary>
    /// <param name="language">The ANSWER's language, for the author-facing name line only. Language comes
    /// FIRST on all three chapter-scoped producers, matching <c>ProductChatPrompt.SystemMessage</c> /
    /// <c>ComposeInstruction</c> / <c>ProductChatBudget.Compose</c>, and is required rather than defaulted
    /// so a new caller cannot ship the untranslated frame.</param>
    /// <param name="authorSummary">The flat <c>ChunkSummary.SummaryText</c>, passed ONLY when
    /// <c>SummaryUserEdited</c> is true. Null otherwise.</param>
    public static BookArtifactBlock ChapterBrief(
        string language, ChapterBrief brief, string? authorSummary, double rank)
    {
        var refs = new List<string> { BookArtifactRefs.ChapterBrief(brief.Order) };
        var sb = new StringBuilder();

        sb.Append(Header(BookArtifactRefs.ChapterBrief(brief.Order)));

        // THE AUTHOR-FACING NAME FIRST, then the shared "## Chapter {Order}:" heading. It
        // leads the block because it is the string the model is meant to reach for when it names this
        // chapter to the author; the heading under it is the cross-feature contract with the whole-book
        // review and stays raw. See AuthorFacingChapterName for why this is rendered rather than taught.
        sb.Append(AuthorFacingChapterName(language, brief.Order, brief.Title)).Append('\n');

        sb.Append(BookContextAssembler.FormatChapterBrief(brief));

        if (!string.IsNullOrWhiteSpace(authorSummary))
        {
            refs.Add(BookArtifactRefs.ChapterSummary(brief.Order));
            sb.Append('\n')
              .Append(Header(BookArtifactRefs.ChapterSummary(brief.Order), "the author's own summary"))
              .Append(authorSummary.Trim());
        }

        return new BookArtifactBlock(BookArtifactKind.ChapterBrief, refs, sb.ToString(), rank);
    }

    /// <summary>
    /// The author's own edited flat summary STANDING ALONE, for a chapter whose structured brief is not
    /// being carried because its raw text is.
    ///
    /// <para>The summary body renders exactly as the sub-block <see cref="ChapterBrief"/> emits, so the
    /// model cannot tell which way it arrived: the claim it licenses is the same. Only the
    /// <c>chapter-summary:&lt;order&gt;</c> ref rides, so an answer never implies a brief it was not
    /// given. The title is taken only for the <see cref="AuthorFacingChapterName"/> line the other two
    /// chapter-scoped blocks carry. Null for a blank summary, so nothing empty can be cited as read.</para>
    /// </summary>
    /// <param name="language">The ANSWER's language, for the author-facing name line only; see
    /// <see cref="AuthorFacingChapterName"/> for why that and not the book's.</param>
    public static BookArtifactBlock? AuthorSummary(
        string language, int order, string? title, string? authorSummary, double rank)
    {
        if (string.IsNullOrWhiteSpace(authorSummary)) return null;

        return new BookArtifactBlock(
            BookArtifactKind.AuthorSummary,
            new[] { BookArtifactRefs.ChapterSummary(order) },
            Header(BookArtifactRefs.ChapterSummary(order), "the author's own summary")
                + AuthorFacingChapterName(language, order, title) + "\n"
                + authorSummary.Trim(),
            rank);
    }

    /// <summary>
    /// An escalated chapter's raw text, carrying the whole-vs-excerpt label the grounding rule branches
    /// on. Returns null for an empty excerpt, so a chapter that yielded nothing never produces a block
    /// the model could cite as having been read.
    /// </summary>
    /// <param name="language">The ANSWER's language, for the author-facing name line only. The
    /// whole-vs-excerpt LABEL above it stays English and unchanged - it is a measured safety property
    /// and the grounding clause quotes its words ('whole chapter', 'EXCERPT') in both languages.</param>
    public static BookArtifactBlock? ChapterText(
        string language, int order, string? title, BookChatExcerpts.Excerpt excerpt, double rank)
    {
        if (!excerpt.HasText) return null;

        var label = string.Format(
            excerpt.IsWholeChapter ? WholeChapterLabelFormat : ExcerptLabelFormat, order);

        // "title:" NAMES WHAT FOLLOWS IT. The grounding clause tells the model to name a chapter to the
        // author "by its title", so this is the line that has to make "its title" findable.
        var heading = string.IsNullOrWhiteSpace(title) ? label : $"{label} title: {title}";

        return new BookArtifactBlock(
            BookArtifactKind.ChapterText,
            new[] { BookArtifactRefs.ChapterText(order) },
            Header(BookArtifactRefs.ChapterText(order))
                + heading + "\n"
                // The author-facing name goes directly under the internal label, so the two numbers for
                // this chapter sit adjacent and each is read with its own description.
                + AuthorFacingChapterName(language, order, title) + "\n"
                + excerpt.Text,
            rank);
    }

    /// <summary>
    /// One review finding: dimension, verdict, severity, status and rationale. NOT the
    /// <c>EvidenceJson</c> blob - nested anchors against a rationale that already carries the claim,
    /// so spending budget on it buys density, not grounding.
    /// </summary>
    public static BookArtifactBlock Finding(BookFinding finding, double rank)
    {
        var sb = new StringBuilder();

        // THE HEADER CARRIES A NAME AS WELL AS THE REF. The ref key is the raw guid the client's findings
        // ledger routes on, and with only that handle the model printed the guid into Hebrew prose. The
        // prompt says a finding is named by its dimension in a sentence and by its ref on the sources
        // line; this label lets the model do the first by copying.
        sb.Append(Header(
            BookArtifactRefs.Finding(finding.Id),
            $"the {finding.Dimension} finding"));
        sb.Append($"Dimension: {finding.Dimension}; verdict: {finding.Verdict}; severity: {finding.Severity}/3; ")
          .Append($"status: {finding.Status}\n");
        sb.Append(finding.Rationale.Trim());

        if (!string.IsNullOrWhiteSpace(finding.SuggestedAction))
            sb.Append("\nSuggested action: ").Append(finding.SuggestedAction!.Trim());

        return new BookArtifactBlock(
            BookArtifactKind.Finding,
            new[] { BookArtifactRefs.Finding(finding.Id) },
            sb.ToString(),
            rank);
    }

    /// <summary>
    /// The character register, rendered through
    /// <see cref="BookContextAssembler.FormatCharacterRegisterBlock"/> - reused, not re-derived, so chat
    /// and the whole-book review name and alias characters identically.
    ///
    /// <para>Provenance is rendered here because the shared renderer does not carry it, and chat must say
    /// it: "confirmed by the author" and "recorded, not yet confirmed" are different claims about the
    /// author's own decisions. Only confirmed entries are listed, so the line never grows with the cast.
    /// The register must ALREADY be suppression-filtered (<c>CharacterRegisterMerge.ForAnalysis</c>).</para>
    /// </summary>
    public static BookArtifactBlock? Register(CharacterRegister? register)
    {
        var body = BookContextAssembler.FormatCharacterRegisterBlock(register);
        if (string.IsNullOrWhiteSpace(body)) return null;

        var sb = new StringBuilder();
        sb.Append(Header(BookArtifactRefs.Register));
        sb.Append(body.Trim());

        var confirmed = register!.Characters
            .Where(c => c.IsCharacter && (c.GenderConfirmed || c.AliasesConfirmed || c.IsCharacterConfirmed))
            .Select(c => c.Name)
            .ToList();

        sb.Append("\nAuthor-confirmed entries: ")
          .Append(confirmed.Count == 0
              ? "none (every value here was extracted, not confirmed by the author)"
              : string.Join(", ", confirmed));

        return new BookArtifactBlock(
            BookArtifactKind.Register, new[] { BookArtifactRefs.Register }, sb.ToString(), Rank: 0);
    }

    /// <summary>What ran, when, on which chapter. METADATA ONLY, deliberately: result bodies are
    /// unbounded, and quoting an old proofread's suggestions back is low-value.</summary>
    /// <param name="entries">Already ordered newest-first and already capped by the reader.</param>
    public static BookArtifactBlock? History(IReadOnlyList<(string Type, int? ChapterOrder, DateTimeOffset At)> entries)
    {
        if (entries.Count == 0) return null;

        var sb = new StringBuilder();
        sb.Append(Header(BookArtifactRefs.History, "editing history: what ran, when, where"));

        foreach (var (type, chapterOrder, at) in entries)
        {
            sb.Append("- ").Append(type);
            sb.Append(chapterOrder.HasValue ? $" on chapter {chapterOrder}" : " on the whole book");
            sb.Append(" at ").Append(at.UtcDateTime.ToString("yyyy-MM-dd HH:mm")).Append(" UTC\n");
        }

        return new BookArtifactBlock(
            BookArtifactKind.History, new[] { BookArtifactRefs.History }, sb.ToString().TrimEnd(), Rank: 0);
    }

    /// <summary>
    /// The three build/staleness statuses as ONE never-dropped block of compact label:value lines. One
    /// block, not three: they are jointly never droppable, so three blocks would only add headers and
    /// chances for a partial drop. The three refs still travel separately, so an answer can cite
    /// <c>status:review</c> alone.
    ///
    /// <para>Every line is a fact the product already derives, never a re-derivation: "behind" is
    /// <c>hasX &amp;&amp; !ready</c>, the review's blocked state is <c>!hasBriefs</c>, and findings are
    /// counted in the ledger's THREE buckets (open / acknowledged / resolved). The acknowledged bucket is not
    /// zero, so a two-bucket sentence would be a wrong status assertion, which the gate counts as
    /// fabrication.</para>
    /// </summary>
    public static BookArtifactBlock Statuses(
        BookSummaryStatus? summary,
        BookReviewStatus? review,
        BookStyleBaselineStatus? styleBaseline)
    {
        // The one header names all THREE refs, comma-joined, so the model can copy any one of them as the
        // prompt's worked example shows ("Sources: chapter-text:7, status:review"). A bare "status" is not
        // a ref BookArtifactRefs.LooksLikeArtifactRef accepts (no colon, not in the keyless allowlist), and
        // the model copied it verbatim ("Sources: ref=status").
        var sb = new StringBuilder();
        sb.Append(Header(
            string.Join(", ", BookArtifactRefs.StatusSummary, BookArtifactRefs.StatusReview, BookArtifactRefs.StatusStyleBaseline),
            "build state of this book, always current"));

        sb.Append("status:summary (Book briefs) - ");
        if (summary == null) sb.Append("could not be read.\n");
        else
        {
            sb.Append($"chapters: {summary.TotalChapters}; with a current brief: {summary.BuiltChapters}; ")
              .Append($"missing or out of date: {summary.StaleCount}; ")
              .Append($"book-level brief built: {Yes(summary.HasSummary)}; ")
              .Append($"state: {SummaryState(summary)}");
            AppendBuild(sb, summary.ActiveBuildJobId, summary.LastUpdatedAt);
        }

        sb.Append("status:review (Developmental review) - ");
        if (review == null) sb.Append("could not be read.\n");
        else
        {
            sb.Append($"state: {ReviewState(review)}; ")
              .Append($"findings: {review.FindingCount} total, {review.OpenFindingCount} untouched, ")
              .Append($"{Acknowledged(review)} acknowledged, {review.ResolvedFindingCount} resolved; ")
              .Append($"chapters covered: {review.ChaptersReviewed} of {review.ChaptersTotal}");
            AppendBuild(sb, review.ActiveBuildJobId, review.LastUpdatedAt);
        }

        sb.Append("status:style-baseline (Style baseline) - ");
        if (styleBaseline == null) sb.Append("could not be read.\n");
        else
        {
            sb.Append($"chapters with a current profile: {styleBaseline.BuiltChapters} of {styleBaseline.TotalChapters}; ")
              .Append($"missing or out of date: {styleBaseline.StaleCount}; ")
              .Append($"state: {BaselineState(styleBaseline)}");
            AppendBuild(sb, styleBaseline.ActiveBuildJobId, styleBaseline.LastUpdatedAt);
        }

        return new BookArtifactBlock(
            BookArtifactKind.Status,
            new[] { BookArtifactRefs.StatusSummary, BookArtifactRefs.StatusReview, BookArtifactRefs.StatusStyleBaseline },
            sb.ToString().TrimEnd(),
            Rank: 0);
    }

    private static void AppendBuild(StringBuilder sb, Guid? activeJob, DateTimeOffset? lastUpdated)
    {
        if (activeJob.HasValue) sb.Append("; a build is running right now");
        if (lastUpdated.HasValue) sb.Append($"; last built {lastUpdated.Value.UtcDateTime:yyyy-MM-dd HH:mm} UTC");
        sb.Append(".\n");
    }

    /// <summary>The stage-spine vocabulary, stated once. The states are the SAME five the Wave 3 spine
    /// renders, derived from the same fields, so chat and the dashboard can never disagree about whether
    /// a stage is behind.
    ///
    /// <para>A BEHIND state names its cause as a <c>reason:</c> field, the same shape as every other fact
    /// here, so the prompt's "where it names a reason, that reason is this book's reason" has a field to
    /// point at. Inside brackets at the end of a line the reason read as an aside, and Hebrew answers
    /// recited the guides' generic causes instead.</para>
    /// </summary>
    private static string SummaryState(BookSummaryStatus s)
    {
        if (s.ActiveBuildJobId.HasValue) return "running";
        if (!s.HasSummary) return "not built yet";
        if (s.IsReady) return "up to date";
        return $"BEHIND; reason: {BehindReason(s)}";
    }

    private static string BehindReason(BookSummaryStatus s)
    {
        var reasons = new List<string>();
        if (s.StaleCount > 0) reasons.Add($"{s.StaleCount} chapter brief(s) missing or out of date");
        if (s.BuiltWithDifferentModel) reasons.Add("built under a different model than the one now configured");
        if (!s.SummaryCoversBuiltChapters) reasons.Add("the book-level brief does not yet cover every built chapter");
        return reasons.Count == 0 ? "a rebuild is required" : string.Join("; ", reasons);
    }

    private static string ReviewState(BookReviewStatus r)
    {
        if (!r.HasBriefs) return "BLOCKED: the book briefs are not built, and the review reads them";
        if (r.ActiveBuildJobId.HasValue) return "running";
        if (!r.HasReview) return "not built yet";
        if (r.IsReady) return "up to date";

        var reasons = new List<string>();
        if (r.StaleVsBriefs) reasons.Add("the briefs were rebuilt after this review");
        if (r.BuiltWithDifferentModel) reasons.Add("built under a different model than the one now configured");
        return $"BEHIND; reason: {(reasons.Count == 0 ? "a rebuild is required" : string.Join("; ", reasons))}";
    }

    private static string BaselineState(BookStyleBaselineStatus s)
    {
        if (s.ActiveBuildJobId.HasValue) return "running";
        if (!s.HasBaseline) return "not built yet";
        if (s.IsReady) return "up to date";

        var reasons = new List<string>();
        if (s.StaleCount > 0) reasons.Add($"{s.StaleCount} chapter profile(s) missing or out of date");
        if (s.BuiltWithDifferentModel) reasons.Add("built under a different model than the one now configured");
        return $"BEHIND; reason: {(reasons.Count == 0 ? "a rebuild is required" : string.Join("; ", reasons))}";
    }

    /// <summary>The third finding bucket, which is not derivable from the other two and is therefore
    /// computed rather than implied. Clamped at zero so an inconsistent snapshot cannot render a
    /// negative count as if it were a fact.</summary>
    private static int Acknowledged(BookReviewStatus r)
        => Math.Max(0, r.FindingCount - r.OpenFindingCount - r.ResolvedFindingCount);

    private static string Yes(bool value) => value ? "yes" : "no";
}
