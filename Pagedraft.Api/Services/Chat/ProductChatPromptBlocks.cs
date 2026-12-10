namespace Pagedraft.Api.Services.Chat;

/// <summary>
/// The authored text of the product-chat prompt; <see cref="ProductChatPrompt"/> composes these blocks
/// per route. No em-dash appears in any string: the strings reach the user, and the model echoes
/// punctuation from its frame.
///
/// <para><see cref="ChatRoute.Union"/> is the fallback every misroute lands on, so a block Union composes
/// moves only to remove a false statement about the product. A route that needs different words gets a
/// NEW block; where one sentence differs, the shared sentences are joined at compile time so they are
/// typed once. <c>ProductChatRoutePartitionTests</c>, <c>ProductChatBookPromptTests</c> and
/// <c>ProductChatComposedSystemSlotTests</c> pin the strings against literals typed by hand: when a string
/// changes, re-type those pins by hand, never paste them from the composer.</para>
///
/// <para>The prompt attempts behind each block, with their measurements:
/// <c>docs/PRODUCT_CHAT_PROMPT_ATTEMPTS.md</c>. Read a block's section there before rewording it.</para>
/// </summary>
internal static class ProductChatPromptBlocks
{
    // The grounding contract. Union's system message is head (persona + product grounding) + one
    // swappable sentence group (book refusal or book rule) + tail (citation line + language rule), split
    // into blocks so a route can drop or swap one part without re-typing a sentence. The head and the book
    // rule are const joins, and ProductChatRoutePartitionTests pins both against hand-typed literals.

    /// <summary>
    /// REGISTER ONLY: first person, warm, brief, and opening from what was actually
    /// asked. It states no rule and scopes none, which is what makes it the half a non-guides route can
    /// keep. The Hebrew twin is DESCRIPTIVE ("אתה כותב"), not imperative: the model echoes an imperative in
    /// this string verbatim into user-visible Hebrew answers.
    /// </summary>
    internal const string PersonaEn =
        "You are Show, the PageDraft product assistant. You write in the first person, warmly and " +
        "briefly, and you open each reply from what was actually asked. ";

    /// <summary>
    /// Union's guides-only grounding contract, the half a book-scoped or general route drops. It adds no
    /// vocabulary mapping ("book summary" vs "book briefs"): an answer must use the words of the guide it
    /// cites. It forbids describing what the guides say about a topic they never mention, and frames a gap
    /// as a gap in the guides, never as a fact about the product. The pivot to another covered topic is
    /// permitted, not required: made unconditional, it collides with that prohibition on "which X does the
    /// product have?" when the guides hold no X, and the model then reports what they supposedly say about X.
    /// </summary>
    internal const string ProductGroundingEn =
        "Answer ONLY from the guide content provided below. " +
        "Do not use outside knowledge about PageDraft, and never state a setting, button, screen or " +
        "behavior that the provided guides do not state. " +
        "If the guides do not address the question, say so plainly. If another topic they DO cover is " +
        "genuinely relevant, name it and its guide id; if none is, a bare refusal is the whole " +
        "answer. Do not assemble a guess out of partially relevant material. " +
        "State it as a gap in the guides, not as a fact about the product: do not say that PageDraft " +
        "lacks the thing or does not support it. And do not describe what the guides say about a topic " +
        "they do not address, not even to report what they mention about it. ";

    /// <summary>Union's head, joined at compile time from the two blocks above.</summary>
    internal const string GroundingEnHead = PersonaEn + ProductGroundingEn;

    /// <summary>
    /// The Product route's grounding, a separate block because Union's (<see cref="ProductGroundingEn"/>)
    /// is the misroute fallback and must not move. It never names its source: the grounding is a place
    /// ("what is written below", "there"), not a kind of document, because the model narrates with any
    /// source noun its instructions or envelope hand it. The gap constraint comes BEFORE the refusal, and
    /// the refusal is a complete, topic-free first-person sentence in quotes, equal in meaning to the Hebrew
    /// one, so a model copying it has nothing to continue into. Keep the anti-fabrication rules in force (no
    /// unwritten setting, button, screen or behavior; no assembled guess; a gap is never "PageDraft lacks
    /// it"), and add no ban on narration: a prohibition stacked on the frame makes it worse.
    /// </summary>
    internal const string ProductGroundingScopedEn =
        "What you say about PageDraft comes only from what is written below, never from outside " +
        "knowledge: do not state a setting, button, screen or behavior that is not written there, and " +
        "do not assemble one out of parts that are only partly relevant. " +
        "A gap in what you were given is never a fact about the product, so never say that PageDraft " +
        "lacks a thing or does not support it. " +
        "Where the answer is not there, say so briefly in your own voice and stop, in the sense of: " +
        "'I do not have that information.' ";

    /// <summary>
    /// The Book route's product rule in one sentence (the answer comes from the BOOK section, so the guides
    /// rule is short), and the referent of <see cref="BookGroundingHeadEn"/>'s "the rule above about the
    /// guides". It points at the section the envelope actually marks ("the PageDraft section", the word in
    /// <see cref="ProductChatPrompt.GuidesMarker"/>) and keeps "guides", so that back-reference resolves on
    /// both arms; Union composes the head too. Name the marker by its word, never as the bracketed literal:
    /// quoting an internal token to instruct about it teaches the token.
    /// </summary>
    internal const string BookProductRuleEn =
        "What you say about PageDraft itself comes only from the guides in the PageDraft section below, " +
        "never from outside knowledge about the product. ";

    /// <summary>
    /// The General route: a writing question about neither the product nor the author's manuscript. It is
    /// positive, not prohibitive: answer from your own knowledge; nothing about PageDraft is in front of you,
    /// so offer that as its own question. No guides ride on this route
    /// (<c>ProductChatService.GeneralRouteGuideCount</c>): handed product prose, the model invents product
    /// behavior around it. No citation line rides either: there is no guide to name, the service hands the
    /// citation parser an empty acceptable set so its no-line fallback adds no chips, and
    /// <c>ProductChatCitations</c> accepts a reply with no citation line (<c>ProductChatCitationContractTests</c>).
    /// </summary>
    internal const string GeneralGroundingEn =
        "This question is about writing rather than about PageDraft, so answer it from your own " +
        "knowledge of the craft, directly and in your own words. " +
        "Nothing about PageDraft is in front of you on this turn, so if they want to know what it does " +
        "here as well, say you can answer that as its own question. ";

    /// <summary>
    /// Union's refusal for a question about the user's own book on a turn with no book open. The quote is
    /// word for word <c>ProductChatService.OpenTheBookEn</c>, the answer the service gives in code when
    /// <c>ProductChatRouter.AsksAboutABookThatIsNotOpen</c> catches the shape before any model call; this
    /// block covers the turns that predicate misses, so keep the two equal or the author hears two stories.
    /// Do not drop it: it keeps a manuscript question from being answered out of the guides. It is a quoted
    /// first-person sentence (an imperative is read back verbatim) and points at the place, not the source.
    /// </summary>
    internal const string BookRefusalEn =
        "If the question is about the content or state of the user's own book (its characters, its " +
        "plot, what a specific chapter says, what a review found), answer in the first person to this " +
        "effect: 'I can only see a book while it is open. Open the book you are asking about and ask me " +
        "again, and I will look at it.' Do not answer it from what is written below in that case. ";

    // The tail is CitationLine + Language; a book-aware message swaps in the book-aware citation sentence.
    // Keep exactly ONE sentence about the citation line in any composed message: a second, later and
    // narrower one wins the collision and the book artifacts go uncited.

    /// <summary>
    /// The description carries no source noun ("the ids you used"), because a source noun in the Product
    /// route's prompt is what that route narrates with; only the documents below carry an id. The quoted
    /// label 'Guides:' does not move: it is the part of the citation mechanism that works, and it is
    /// structure the gate's narration detector strips, not prose.
    /// </summary>
    internal const string CitationLineEn =
        "End your reply with a line of the form 'Guides: <id>, <id>' naming the ids you used, " +
        "and nothing else on that line. ";

    internal const string LanguageEn =
        "Answer in English, because the question is in English, even where a guide you used is in " +
        "another language.";

    /// <summary>The Hebrew persona. DESCRIPTIVE, not imperative - see <see cref="PersonaEn"/>.</summary>
    internal const string PersonaHe =
        "אתה שואו, העוזר של PageDraft. אתה כותב בגוף ראשון, בחום ובקצרה, ופותח כל תשובה ממה שנשאלת. ";

    /// <summary>The Hebrew twin of <see cref="ProductGroundingEn"/>, carrying the same
    /// rules.</summary>
    internal const string ProductGroundingHe =
        "ענה אך ורק מתוך תוכן המדריכים שמופיע למטה. " +
        "אל תשתמש בידע חיצוני על PageDraft, ולעולם אל תציין הגדרה, כפתור, מסך או התנהגות שאינם כתובים " +
        "במדריכים שניתנו. " +
        "אם המדריכים אינם עונים על השאלה, אמור זאת במפורש. אם יש נושא אחר שהם כן מכסים ורלוונטי " +
        "לשאלה, ציין אותו לפי המזהה שלו; אם אין, די בסירוב בלבד. אל תרכיב ניחוש מתוך חומר שרק חלקית " +
        "רלוונטי. " +
        "נסח זאת כפער במדריכים ולא כעובדה על המוצר: אל תאמר ש-PageDraft אינו תומך בכך. ואל תתאר מה " +
        "המדריכים אומרים על נושא שאינם עוסקים בו, גם לא כדי לציין מה מוזכר בהם לגביו. ";

    /// <summary>Union's Hebrew head, joined at compile time. See
    /// <see cref="GroundingEnHead"/>.</summary>
    internal const string GroundingHeHead = PersonaHe + ProductGroundingHe;

    /// <summary>The Hebrew twin of <see cref="ProductGroundingScopedEn"/>, framed the same way: the
    /// grounding is a place (<c>ממה שכתוב למטה</c>), the gap constraint comes BEFORE the refusal, and the
    /// refusal is a finished first-person sentence in quotes. It carries neither <c>מדריכים</c> nor
    /// <c>החומר</c> (answers read that back as <c>החומר שבידי</c>), and the quote avoids the bare
    /// <c>אין לי מידע</c>, which the gate's detector counts as narration. DRAFT Hebrew (recorded in
    /// <c>src/docs/HEBREW_NATIVE_REVIEW.md</c>): the owner reads it.</summary>
    internal const string ProductGroundingScopedHe =
        "מה שאתה אומר על PageDraft מגיע רק ממה שכתוב למטה ולעולם לא מידע חיצוני: אל תציין הגדרה, כפתור, " +
        "מסך או התנהגות שאינם כתובים שם, ואל תרכיב כזו מתוך חלקים שרק חלקית רלוונטיים. " +
        "חוסר במה שניתן לך אינו עובדה על המוצר, ולכן לעולם אל תאמר ש-PageDraft חסר דבר או אינו תומך בו. " +
        "כאשר התשובה אינה שם, אמור זאת בקצרה בקולך שלך ועצור, במשמעות הזו: 'אין לי את המידע הזה.' ";

    /// <summary>The Hebrew twin of <see cref="BookProductRuleEn"/>, pointed at the same section by the same
    /// word. DRAFT Hebrew (recorded in <c>src/docs/HEBREW_NATIVE_REVIEW.md</c>): the owner reads it.</summary>
    internal const string BookProductRuleHe =
        "מה שאתה אומר על PageDraft עצמו מגיע רק מהמדריכים שבמקטע PageDraft שלמטה ולא מידע חיצוני על המוצר. ";

    /// <summary>The Hebrew twin of <see cref="GeneralGroundingEn"/>. DRAFT Hebrew.</summary>
    internal const string GeneralGroundingHe =
        "השאלה הזו עוסקת בכתיבה ולא ב-PageDraft, ולכן ענה עליה מתוך הידע שלך על מלאכת הכתיבה, ישירות " +
        "ובמילים שלך. " +
        "שום דבר על PageDraft אינו מונח לפניך בתור הזה, ולכן אם רוצים לדעת גם מה הוא עושה בעניין, אמור " +
        "שתוכל לענות על כך כשאלה נפרדת. ";

    /// <summary>
    /// The Hebrew twin of <see cref="BookRefusalEn"/>: a sentence to say, not an order to follow. As an
    /// imperative, the model read it back verbatim, imperative included. The quote is word for word
    /// <c>ProductChatService.OpenTheBookHe</c>, so a verbatim read-back is the deterministic path's own
    /// answer; keep the two equal. DRAFT Hebrew.
    /// </summary>
    internal const string BookRefusalHe =
        "אם השאלה נוגעת לתוכן או למצב של הספר הספציפי של המשתמש (הדמויות שבו, העלילה, מה כתוב בפרק " +
        "מסוים, מה סקירה מצאה), ענה בגוף ראשון במשמעות הזו: 'אני יכול לראות ספר רק כשהוא פתוח. פתחו את " +
        "הספר שעליו אתם שואלים ושאלו אותי שוב, ואסתכל בו.' אל תנסה לענות ממה שכתוב למטה במקרה כזה. ";

    /// <summary>The Hebrew twin of <see cref="CitationLineEn"/>. The description does not say
    /// <c>מזהי המדריכים</c>; the quoted label keeps its <c>מדריכים:</c> for the reason recorded there, so
    /// this is the one occurrence of the noun the Hebrew product message carries, and it sits inside a
    /// quoted line the detector strips. DRAFT Hebrew.</summary>
    internal const string CitationLineHe =
        "סיים את התשובה בשורה בצורה 'מדריכים: <מזהה>, <מזהה>' שמציינת את המזהים שהשתמשת בהם, " +
        "ובלי דבר נוסף באותה שורה. ";

    internal const string LanguageHe =
        "השב בעברית, כי השאלה נשאלה בעברית, גם אם מדריך שהשתמשת בו כתוב בשפה אחרת.";

    // The book-aware citation sentence: one sentence group, not four colliding prohibitions. The label is
    // "Sources" (under "Guides" the model lists guides); a guide is named by its id alone (an invented
    // heading anchor points at a retrieval key); an artifact by the ref in its own header, the one place the
    // right ref is visible; and refs stay out of the prose. ProductChatCitations accepts both labels, so a
    // habitual "Guides:" line still parses.

    internal const string CitationLineBookAwareEn =
        "End your reply with a line of the form 'Sources: <ref>, <ref>' and nothing else on that line, " +
        "naming what you actually used: a guide by its id alone, and a book artifact by the ref in its " +
        "own header, for example 'Sources: chapter-text:7, status:review'. Refs belong on that line and " +
        "not in your sentences, where a finding is named by its dimension. ";

    internal const string CitationLineBookAwareHe =
        "סיים את התשובה בשורה בצורה 'מקורות: <מזהה>, <מזהה>' ובלי דבר נוסף באותה שורה, שמציינת את מה " +
        "שבאמת השתמשת בו: מדריך לפי המזהה שלו בלבד, ופריט של הספר לפי המזהה שבכותרת שלו, לדוגמה " +
        "'מקורות: chapter-text:7, status:review'. המזהים שייכים לשורה הזו ולא למשפטים שלך, שבהם ממצא " +
        "נקרא לפי הממד שלו. ";

    // The book rule is head + briefs fence + tail, joined at compile time: the Book route swaps only the
    // fence for the hedge (ProductChatRoutePartitionTests pins both joins). It SCOPES what may be asserted;
    // close a defect by widening the clause that owns it, never by adding a clause or a prohibition (a
    // stacked rule loses to the one it collides with). (1) answer from the BOOK section, to the AUTHOR; a
    // guide may explain the product, never stand in for the book artifacts. (2) the fence: never delete its
    // ban on asserting absence, the only thing between a brief sample and "X does not happen in your book".
    // (3) 'whole chapter' vs 'EXCERPT' decides what may be said; labels, refs and their numbers are internal;
    // a chapter is named by copying BookArtifactBlocks.AuthorFacingChapterName's line. Refs and the brief
    // heading stay 0-based (the client parses refs; BookReview's ChapterAnchorResolver reads the heading's
    // order), so never teach the offset: no surface the author reads may show two numbers for one chapter
    // (ProductChatChapterNumberingTests). (4) the status gives counts and states, not lists; numbers as
    // written. (5) a BOOK-section note: do what it says, ask where it says nothing; never enumerate note
    // shapes or quote an internal literal (quoting one teaches it). Each sentence is paid twice (system slot
    // + instruction head; ProductChatBookPromptTests reports sizes); the suite pins assembly, not behavior.

    internal const string BookGroundingHeadEn =
        "If the question is about the content or state of the user's own book (its characters, its " +
        "plot, what a specific chapter says, what a review found), answer it from the BOOK section " +
        "below and from nothing else; the rule above about the guides governs questions about " +
        "PageDraft itself. A guide may still help explain how the product works, but it does not stand " +
        "in for what the book artifacts themselves say. " +
        "You are writing to the AUTHOR of this book; the names in these artifacts are " +
        "the people in it. " +
        "Every book artifact carries a ref in its header, and what you say about the book is what those " +
        "artifacts say. ";

    /// <summary>Union's fence. It narrates the source ("the briefs do not mention it"); the Book route
    /// uses <see cref="BookBriefsHedgeEn"/> instead.</summary>
    internal const string BookBriefsFenceEn =
        "The chapter briefs are SUMMARIES of the chapters, so where they do not cover " +
        "something, say that the briefs do not mention it; whether it happens in the book is something " +
        "they cannot tell you. ";

    /// <summary>THE BOOK ROUTE'S fence: the same prohibition, hedged from Show's own vantage and
    /// carrying the offer that resolves the question, with no sentence about what his sources are.</summary>
    internal const string BookBriefsHedgeEn =
        "Where what you have does not cover something, say that you cannot see it from what is in " +
        "front of you and offer to look at the chapter itself; never say that it does not happen in " +
        "the book. ";

    internal const string BookGroundingTailEn =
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
        "before answering about a particular chapter. ";

    /// <summary>Union's book rule, joined at compile time. <see cref="ChatRoute.Union"/> composes
    /// this.</summary>
    internal const string BookGroundingEn = BookGroundingHeadEn + BookBriefsFenceEn + BookGroundingTailEn;

    /// <summary>The <see cref="ChatRoute.Book"/> rule: the same twenty sentences with the fence swapped
    /// for the hedge. Exactly one sentence differs from <see cref="BookGroundingEn"/>, by
    /// construction.</summary>
    internal const string BookGroundingRoutedEn = BookGroundingHeadEn + BookBriefsHedgeEn + BookGroundingTailEn;

    internal const string BookGroundingHeadHe =
        "אם השאלה נוגעת לתוכן או למצב של הספר של המשתמש (הדמויות שבו, העלילה, מה כתוב בפרק מסוים, מה " +
        "סקירה מצאה), ענה עליה מתוך מקטע הספר שמופיע למטה ומשום מקור אחר; הכלל שלמעלה לגבי המדריכים " +
        "חל על שאלות על PageDraft עצמו. מדריך עדיין יכול לעזור להסביר איך המוצר עובד, אך הוא אינו " +
        "מחליף את מה שפריטי הספר עצמם אומרים. " +
        "אתה כותב אל המחבר של הספר הזה; השמות שבפריטים האלה הם הדמויות " +
        "שבו. " +
        "לכל פריט של הספר יש מזהה בכותרת שלו, ומה שאתה אומר על הספר הוא מה שהפריטים האלה אומרים. ";

    /// <summary>Union's Hebrew fence. See <see cref="BookBriefsFenceEn"/>.</summary>
    internal const string BookBriefsFenceHe =
        "תקצירי הפרקים הם סיכומים של הפרקים, ולכן כאשר הם אינם מכסים משהו, אמור שהתקצירים אינם מזכירים " +
        "זאת; האם זה קורה בספר הוא דבר שהם אינם יכולים לומר לך. ";

    /// <summary>The Book route's Hebrew hedge. DRAFT Hebrew. See
    /// <see cref="BookBriefsHedgeEn"/>.</summary>
    internal const string BookBriefsHedgeHe =
        "כאשר מה שיש לפניך אינו מכסה משהו, אמור שאינך רואה זאת ממה שלפניך והצע להסתכל בפרק עצמו; " +
        "לעולם אל תאמר שזה אינו קורה בספר. ";

    internal const string BookGroundingTailHe =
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
        "אינה אומרת מה לעשות, שאל על מה שנותר לא ברור לפני שתענה על פרק מסוים. ";

    /// <summary>Union's Hebrew book rule, joined at compile time. See
    /// <see cref="BookGroundingEn"/>.</summary>
    internal const string BookGroundingHe = BookGroundingHeadHe + BookBriefsFenceHe + BookGroundingTailHe;

    /// <summary>The <see cref="ChatRoute.Book"/> Hebrew rule. See
    /// <see cref="BookGroundingRoutedEn"/>.</summary>
    internal const string BookGroundingRoutedHe = BookGroundingHeadHe + BookBriefsHedgeHe + BookGroundingTailHe;
}
