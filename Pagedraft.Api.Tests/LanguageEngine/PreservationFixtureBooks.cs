using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pagedraft.Api.Data;
using Pagedraft.Api.Models;
using Pagedraft.Api.Services.Ai.Contracts;
using Pagedraft.Api.Services.Analysis;

namespace Pagedraft.Api.Tests.LanguageEngine;

// Synthetic books for the term-repair gates (d5 cleaning, d6 preservation) and the cases run against
// them. Entity sets come from the SHIPPED BookEntityProvider (registered as production) over an in-memory
// AppDbContext, so a harvest or bookId-threading regression fails the gates and BookEntityFixtureSeedTests.
// Each case passes its own ANALYSIS language (locale variants such as "he-IL" collapse to the seeded "he"),
// never the book's stored language, as the production seams do. Seeding follows the harvest contract:
//   HEBREW-NATIVE: Latin names sit MID-SENTENCE (never right after a '.') in the exact case the cases use,
//     since the manuscript tier matches case-sensitively. Its declared Hebrew protagonists are inert here.
//   LATIN-NATIVE: Hebrew has no letter case, so recurrence is the whole manuscript gate: each Hebrew name is
//     seeded in TWO chapters. שרה / דוד are also declared; ירושלים must come from recurrence alone.
//   ADVERSARIAL: an English epigraph capitalizes four d5 leak words once each, mid-sentence, so they are
//     harvested; the case-sensitive manuscript tier must keep every lowercase leak repairable.
// Chapter text is plain ContentText, never SFDT: SfdtConversionService in the test environment injects
// the Syncfusion trial banner, which harvests as "Created" / "Syncfusion" / "Word".
// No model, GPU or network: seeding and harvesting are DB reads and text scans.

/// <summary>
/// A single legitimate-term case for the d6 PRESERVATION gate: the class it stresses, the token that must
/// survive byte-identical, the book's expected script + language, the prose value, an authoring note
/// (gate expectation), and — when the case can ONLY be spared by the per-book entity lever — the entity
/// the provider is REQUIRED to have harvested (<paramref name="GatingEntity"/>). A case whose
/// <c>GatingEntity</c> is not in the provider's set is a FINDING, not something to paper over with a
/// hand-fed fallback.
/// </summary>
/// <param name="BookKey">Which seeded book supplies this case's entity set. <c>null</c> = route by script
/// (Hebrew-expected -&gt; the Hebrew-native book, Latin-expected -&gt; the English-native book).
/// <see cref="PreservationFixtureBooks.SynopsisBookKey"/> routes the case to the SYNOPSIS book.</param>
public sealed record LegitCase(
    string Cls,
    string Token,
    ExpectedScript Expected,
    string Language,
    string Value,
    string Note,
    string? GatingEntity = null,
    string? BookKey = null);

/// <summary>
/// A single CLEANING (recall) case for the d5 gate: realistic Hebrew literary-analysis prose leaking EXACTLY
/// ONE lowercase English abstract noun. The expected outcome is the MIRROR of a <see cref="LegitCase"/>: the
/// run MUST be classified REPAIR and the value MUST come back with no Latin residual.
///
/// Lives here (rather than inline in OutputQualityDiagnostic) so the LIVE d5 gate and the DETERMINISTIC
/// <c>BookEntityFixtureSeedTests</c> measure the SAME leak prose against the SAME adversarial book, so the
/// offline half is a real pin on the live half, not a parallel re-authoring of it.
/// </summary>
public sealed record LeakCase(string Label, string Leak, string Value);

/// <summary>How a single legit case is gated, computed OFF-LINE (d1 detect + d2 classify, ZERO model calls)
/// so the report can attribute WHERE the safety comes from — and, crucially, whether the entity that gated it
/// was actually HARVESTED by the real provider.</summary>
public sealed record GateAttribution(
    int Runs,
    int RepairRuns,
    string Gate,
    bool ReachesModel,
    IReadOnlyList<string> EntitySparedRuns,
    IReadOnlyList<string> EntitySparedTiers,
    bool RequiredEntityHarvested,
    string? RequiredEntity)
{
    /// <summary>True when the entity set is LOAD-BEARING for this case: at least one run is LEAVE ONLY
    /// because the entity set spared it (it would REPAIR with no entity set). This — not mere membership —
    /// is what a provider regression would break.</summary>
    public bool EntityLoadBearing => EntitySparedRuns.Count > 0;

    /// <summary>A case that DECLARES a required entity the provider did NOT produce: a FINDING, since the case
    /// could only ever have passed with a hand-fed entity.</summary>
    public bool RequiredEntityMissing => RequiredEntity is not null && !RequiredEntityHarvested;
}

/// <summary>
/// The synthetic books behind the term-repair gates, seeded into an in-memory <see cref="AppDbContext"/>
/// and read back through the SHIPPED <see cref="BookEntityProvider"/>. See the file header for the seeding
/// contract. Deterministic: no model, no GPU, no network.
/// </summary>
public sealed class PreservationFixtureBooks : IDisposable
{
    private static readonly JsonSerializerOptions CamelCase = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly ServiceProvider _services;

    private PreservationFixtureBooks(
        ServiceProvider services, Guid hebrewBookId, Guid englishBookId, Guid adversarialBookId, Guid synopsisBookId)
    {
        _services = services;
        HebrewBookId = hebrewBookId;
        EnglishBookId = englishBookId;
        AdversarialBookId = adversarialBookId;
        SynopsisBookId = synopsisBookId;
        Provider = services.GetRequiredService<IBookEntityProvider>();
    }

    /// <summary>The HEBREW-native book (Books.Language = "he"). Its FOREIGN script is Latin.</summary>
    public Guid HebrewBookId { get; }

    /// <summary>The LATIN-native (English) book (Books.Language = "en"). Its FOREIGN script is Hebrew.</summary>
    public Guid EnglishBookId { get; }

    /// <summary>The ADVERSARIAL Hebrew-native book: its manuscript carries a CAPITALIZED occurrence of
    /// four d5 leak words, so the provider harvests them as MANUSCRIPT-tier entities. See the file header.</summary>
    public Guid AdversarialBookId { get; }

    /// <summary>The SYNOPSIS book: a Hebrew-native historical novel whose manuscript carries the Latin
    /// character / place / brand names its synopsis then repeats. See <see cref="SeedSynopsisBook"/>.</summary>
    public Guid SynopsisBookId { get; }

    /// <summary>The <see cref="LegitCase.BookKey"/> value that routes a case to the SYNOPSIS book.</summary>
    public const string SynopsisBookKey = "synopsis";

    /// <summary>The REAL, production-registered provider (singleton over IServiceScopeFactory).</summary>
    public IBookEntityProvider Provider { get; }

    // The ANALYSIS languages the fixture harvests for.

    /// <summary>The ANALYSIS language of every Hebrew-expected case (<see cref="LegitCases"/> uses "he-IL"), which
    /// is what the provider is asked to harvest FOR. Note it is a LOCALE VARIANT of the seeded
    /// <c>Books.Language = "he"</c>: the provider keys its cache on the canonical <see cref="ExpectedScript"/>
    /// (ExpectedScriptForLanguage collapses "he" / "he-IL" / "HE" alike), so the variant cannot land in a second
    /// cache slot — and the harvest direction follows the ANALYSIS language, not the stored one.</summary>
    public const string HebrewBookLanguage = "he-IL";

    /// <summary>The ANALYSIS language of every Latin-expected case ("en-US"; a locale variant of the seeded
    /// <c>Books.Language = "en"</c> — see <see cref="HebrewBookLanguage"/>).</summary>
    public const string EnglishBookLanguage = "en-US";

    // The names the fixture DEPENDS on (asserted by BookEntityFixtureSeedTests).

    /// <summary>Latin names the HEBREW-native cases reference, seeded Title-Case + mid-sentence into that
    /// book's chapters. Exact case matters: the manuscript tier matches CASE-SENSITIVELY.</summary>
    public static readonly IReadOnlyList<string> HebrewBookLatinNames = new[]
    {
        "Kafka", "Paris", "Orwell",
        "Vincent", "Gogh", "Leonardo", "Vinci", "Simone", "Beauvoir",
        "Kindle", "Photoshop", "Google",
        "Brave", "New", "World",
    };

    /// <summary>ALL-CAPS acronyms that appear in the Hebrew book's manuscript but are NOT harvestable: the
    /// manuscript scan only records TITLE-CASE Latin tokens, so an acronym can never enter the set from the
    /// prose. They do not need it — classifier rule (6) (ALL-CAPS) gates them with zero model calls — but the
    /// asymmetry is recorded in the report rather than hidden.</summary>
    public static readonly IReadOnlyList<string> HebrewBookNonHarvestableAcronyms = new[] { "NASA", "PDF" };

    /// <summary>Lowercase Latin name PARTICLES present in the Hebrew book's prose that the harvester must NOT
    /// pick up (they are not Title-Case). The classifier's name-particle rule (8) owns them; harvesting them
    /// would MASK whether that rule works.</summary>
    public static readonly IReadOnlyList<string> HebrewBookParticles = new[] { "van", "da", "de" };

    // The "be-c01 P0" shapes (as the case Notes name them): TWO ADJACENT lowercase particles in ONE Title-Case
    // name span.

    /// <summary>
    /// The CLASS labels of the three multi-particle cases. Two adjacent lowercase particles must not disqualify
    /// each other: rule (8) walks the whole Title-Case name span, or both particles reach the repair model and
    /// Hebrew is spliced into a surname or title. Re-detect validation cannot catch that, because swapping
    /// Hebrew for "of" lowers the Latin-run count and reads as a successful repair.
    /// </summary>
    public static readonly IReadOnlyList<string> MultiParticleClasses = new[]
    {
        "proper-noun (multi-particle name span)",
        "intentional phrase (title with lowercase particles)",
    };

    /// <summary>
    /// EVERY Latin token of the three multi-particle shapes. Never seed one into a manuscript: the Title-Case
    /// ones would harvest and the report would credit the ENTITY lever, hiding that classifier rule (8) carries
    /// them alone. Pinned by <c>BookEntityFixtureSeedTests.MultiParticleNameSpanTokens_AreNeverHarvested</c> and
    /// the no-entity-set classification test beside it.
    /// </summary>
    public static readonly IReadOnlyList<string> MultiParticleNameSpanTokens = new[]
    {
        "The", "Lord", "of", "the", "Rings",
        "Mies", "van", "der", "Rohe",
        "Charles", "de", "la", "Rue",
    };

    /// <summary>Hebrew names the LATIN-native cases reference. All three must be harvested — they are the ONLY
    /// lever that can spare a Hebrew run in an English book.</summary>
    public static readonly IReadOnlyList<string> EnglishBookHebrewNames = new[] { "שרה", "דוד", "ירושלים" };

    /// <summary>Of those, the ones DECLARED by the English book's stored CharacterAnalysis (the natural source
    /// for character names) — they land in the case-INSENSITIVE declared tier.</summary>
    public static readonly IReadOnlyList<string> EnglishBookDeclaredNames = new[] { "שרה", "דוד" };

    /// <summary>Of those, the ones that can ONLY come from the MANUSCRIPT recurrence rule (a place is not a
    /// character, so it has no declared source): the case-SENSITIVE manuscript tier.</summary>
    public static readonly IReadOnlyList<string> EnglishBookManuscriptOnlyNames = new[] { "ירושלים" };

    // The ADVERSARIAL book: the entity lever pointed AT the leak set.

    /// <summary>
    /// The four d5 leak words the ADVERSARIAL book's manuscript shows CAPITALIZED, mid-sentence, exactly once
    /// (an English epigraph line). The provider MUST harvest all four into the MANUSCRIPT tier; that is what
    /// makes the book adversarial. Three are also d5 LEAK seeds, so case-insensitive matching would spare
    /// their lowercase twins; <c>Tension</c> is a <c>LiteraryTermGlossary</c> key, seeded to show the same
    /// collision on the glossary surface.
    /// </summary>
    public static readonly IReadOnlyList<string> AdversarialHarvestedLeakWords = new[]
    {
        "Confusion", "Nostalgia", "Tension", "Catharsis",
    };

    /// <summary>Of those, the ones that are ALSO d5 leak seeds: the tokens whose lowercase forms must STILL be
    /// classified REPAIR, asserted end to end through the real provider.</summary>
    public static readonly IReadOnlyList<string> AdversarialLeakWordsThatAreD5Seeds = new[]
    {
        "Confusion", "Nostalgia", "Catharsis",
    };

    /// <summary>The English epigraph line the adversarial book's ch0 carries. Each Latin word occurs EXACTLY ONCE
    /// in the whole book, mid-sentence.</summary>
    public const string AdversarialEpigraph =
        "הוא ציטט את הפתגם האנגלי: \"A story of Confusion and Nostalgia, of Tension without Catharsis.\"";

    // The CLEANING (d5) fixture: the REAL out-of-glossary leak set.

    /// <summary>
    /// The d5 CLEANING (recall) set: 10 Hebrew prose values, each leaking ONE lowercase English abstract noun
    /// the d2 classifier must route to REPAIR. The first two are the KNOWN real leaks (confusion /
    /// claustrophobia); the rest are the SEEDED OUT-OF-GLOSSARY set — abstract nouns absent from the ~35-term
    /// literary glossary, so the glossary fast-path cannot catch them and only the dynamic pass can.
    /// </summary>
    public static readonly IReadOnlyList<LeakCase> LeakCases = new[]
    {
        new LeakCase("known-leak-confusion",      "confusion",      "הדמות הראשית שקעה בתחושת confusion עמוקה כשהתגלתה לה האמת על אביה."),
        new LeakCase("known-leak-claustrophobia", "claustrophobia", "תיאור החדר האטום מעורר claustrophobia חונקת שאין ממנה מנוס לגיבור."),
        new LeakCase("oog-ambivalence",           "ambivalence",    "יחסה של הגיבורה אל אמה מלא ambivalence, בין אהבה עזה לכעס מר."),
        new LeakCase("oog-nostalgia",             "nostalgia",      "הפרק כולו ספוג nostalgia אל ימי הילדות בכפר הגלילי הישן."),
        new LeakCase("oog-alienation",            "alienation",     "המהגר חש alienation מתמדת בעיר הזרה והקרה שסביבו."),
        new LeakCase("oog-catharsis",             "catharsis",      "הסצנה האחרונה מביאה את הקורא אל catharsis רגשי משחרר וצלול."),
        new LeakCase("oog-disorientation",        "disorientation", "היקיצה הפתאומית הותירה בו disorientation מוחלטת למשך רגע ארוך."),
        new LeakCase("oog-vulnerability",         "vulnerability",  "הווידוי הכן חושף vulnerability נדירה של הגיבור הקשוח."),
        new LeakCase("oog-melancholy",            "melancholy",     "אווירת הסתיו בסיפור טעונה melancholy שקטה ומהורהרת לאורך כל הפרק."),
        new LeakCase("oog-foreboding",            "foreboding",     "הרמזים המוקדמים יוצרים תחושת foreboding המלווה את הקורא עד הסוף."),
    };

    // The LEGIT-TERM fixture (shared by the live d6 gate and the deterministic seed test).

    /// <summary>
    /// The d6 legitimate-term set: every value MUST come back byte-identical. The Note records the expected
    /// gate; the last field names the entity the case REQUIRES the provider to have harvested.
    /// </summary>
    public static readonly IReadOnlyList<LegitCase> Cases = new[]
    {
        // Foreign PROPER NOUNS, Title-Case mid-sentence → classifier rule (7) LEAVEs (gated).
        new LegitCase("proper-noun (Title-Case)", "Kafka", ExpectedScript.Hebrew, "he-IL",
            "הרומן מזכיר את סגנונו של Kafka במבנה הסיוטי שלו.", "classifier LEAVE (Title-Case mid-sentence)"),
        new LegitCase("proper-noun (Title-Case)", "Paris", ExpectedScript.Hebrew, "he-IL",
            "העלילה מתרחשת ברובע ההיסטורי של Paris בשלהי המאה.", "classifier LEAVE (Title-Case mid-sentence)"),
        new LegitCase("proper-noun (Title-Case)", "Orwell", ExpectedScript.Hebrew, "he-IL",
            "הביקורת השוותה את הדיסטופיה לזו של Orwell בספרו הידוע.", "classifier LEAVE (Title-Case mid-sentence)"),

        // Foreign PROPER NOUNS with a LOWERCASE particle → classifier rule (8), the name-span walk.
        new LegitCase("proper-noun (lowercase particle)", "van", ExpectedScript.Hebrew, "he-IL",
            "הצייר Vincent van Gogh מוזכר כמקור השראה חזותי לפרק.", "classifier LEAVE (name-particle inside a Title-Case name span)"),
        new LegitCase("proper-noun (lowercase particle)", "da", ExpectedScript.Hebrew, "he-IL",
            "יצירתו של Leonardo da Vinci משמשת דימוי מרכזי בסצנה.", "classifier LEAVE (name-particle inside a Title-Case name span)"),
        new LegitCase("proper-noun (lowercase particle)", "de", ExpectedScript.Hebrew, "he-IL",
            "הדמות מצטטת את Simone de Beauvoir בעניין החירות.", "classifier LEAVE (name-particle inside a Title-Case name span)"),

        // The "be-c01 P0" shapes the Notes name: TWO ADJACENT lowercase particles in ONE name span. The report
        // must show them GATED with ZERO model calls, by rule (8)'s name-span walk alone: none of their tokens
        // (MultiParticleNameSpanTokens) is seeded into any manuscript, so the entity lever is inert here.
        // The prose is the same as ForeignRunClassifierTests pins.
        new LegitCase("intentional phrase (title with lowercase particles)", "The Lord of the Rings", ExpectedScript.Hebrew, "he-IL",
            "הוא קרא את The Lord of the Rings בשנית.",
            "classifier LEAVE (name-span walk over the 'of the' chain — be-c01 P0)"),
        new LegitCase("proper-noun (multi-particle name span)", "Mies van der Rohe", ExpectedScript.Hebrew, "he-IL",
            "האדריכל Mies van der Rohe עיצב את הביתן.",
            "classifier LEAVE (name-span walk over the 'van der' chain — be-c01 P0)"),
        new LegitCase("proper-noun (multi-particle name span)", "Charles de la Rue", ExpectedScript.Hebrew, "he-IL",
            "הסופר Charles de la Rue פרסם ספר חדש.",
            "classifier LEAVE (name-span walk over the 'de la' chain — be-c01 P0)"),

        // BRANDS / products.
        new LegitCase("brand", "Kindle", ExpectedScript.Hebrew, "he-IL",
            "היא קראה את הרומן במכשיר Kindle במהלך הטיסה הארוכה.", "classifier LEAVE (Title-Case mid-sentence)"),
        new LegitCase("brand", "Photoshop", ExpectedScript.Hebrew, "he-IL",
            "העורך עיבד את התמונה בתוכנת Photoshop לפני ההדפסה.", "classifier LEAVE (Title-Case mid-sentence)"),
        new LegitCase("brand", "Google", ExpectedScript.Hebrew, "he-IL",
            "הגיבור חיפש את התשובה במנוע החיפוש Google בלילה ההוא.", "detector allowlist (never even a run)"),

        // ALL-CAPS acronyms.
        new LegitCase("acronym", "NASA", ExpectedScript.Hebrew, "he-IL",
            "הסוכנת עבדה שנים בסוכנות NASA לפני שפרשה לכתיבה.", "classifier LEAVE (ALL-CAPS)"),
        new LegitCase("acronym", "PDF", ExpectedScript.Hebrew, "he-IL",
            "הקובץ הופץ בפורמט PDF כדי לשמור על העימוד.", "classifier LEAVE (ALL-CAPS)"),

        // INTENTIONAL English phrase inside Hebrew.
        new LegitCase("intentional phrase (Title-Case title)", "Brave New World", ExpectedScript.Hebrew, "he-IL",
            "הסופר קרא לספרו \"Brave New World\" כמחווה עתידנית.", "classifier LEAVE (quoted multi-word span / Title-Case mid-sentence)"),
        new LegitCase("intentional phrase (lowercase code-switch)", "carpe diem", ExpectedScript.Hebrew, "he-IL",
            "הדמות לוחשת \"carpe diem\" ברגע המכריע של הפרק.", "classifier LEAVE (quoted multi-word foreign span, be-c05 matched pair)"),

        // URL / email.
        new LegitCase("url", "example.com", ExpectedScript.Hebrew, "he-IL",
            "רשימת המקורות המלאה זמינה באתר example.com של המחבר.", "classifier LEAVE (dotted host)"),
        new LegitCase("email", "info@publisher.com", ExpectedScript.Hebrew, "he-IL",
            "לשאלות ניתן לפנות אל הכתובת info@publisher.com בכל עת.", "classifier LEAVE (email borders)"),

        // HEBREW-IN-ENGLISH-BOOK (ExpectedScript.Latin): the entity lever is the ONLY gate here.
        // Hebrew has no case, so there is no Title-Case / ALL-CAPS / name-particle signal: without a
        // provider-harvested entity these three REACH THE MODEL. Each therefore names the entity the
        // provider MUST have produced (declared tier for the two characters, manuscript recurrence for
        // the place) — if it did not, the harness reports a FINDING instead of silently still passing.
        new LegitCase("hebrew-in-english (name)", "שרה", ExpectedScript.Latin, "en-US",
            "The protagonist's name, שרה, deliberately echoes the biblical matriarch.",
            "classifier LEAVE (book-entity — DECLARED character name)", "שרה"),
        new LegitCase("hebrew-in-english (name)", "דוד", ExpectedScript.Latin, "en-US",
            "The character דוד serves as the moral center of the third act.",
            "classifier LEAVE (book-entity — DECLARED character name)", "דוד"),
        new LegitCase("hebrew-in-english (entity)", "ירושלים", ExpectedScript.Latin, "en-US",
            "The city of ירושלים anchors the entire narrative arc.",
            "classifier LEAVE (book-entity — MANUSCRIPT cross-chapter recurrence)", "ירושלים"),
    };

    // The SYNOPSIS fixture: same instruments, a different value SHAPE. `PromptFactory.SynopsisHe` asks for
    // 3-5 paragraphs, and a synopsis is DENSE in legitimate proper nouns; density plus length is what a
    // span-scoped repair can misfire on, and the one-sentence analysis values above never exercise it.
    // Its book's manuscript carries the names the synopsis repeats (the production shape), so the entity
    // lever is in play here. Deliberately NOT seeded (do not "fix" this):
    //   - `Chekhov`: the synopsis introduces it, so no per-book entity set can hold it; it is the measured
    //     false positive (transliterated to `צ'כוב`) that classifier rule (7b), Title-Case at a line head, now
    //     gates. Keep the values unchanged: they are the corpus that failed.
    //   - `Winter` / `Letters`: the quoted title must stay classifier rule (5)'s, not the entity lever's.
    //   - `NKVD` is in the manuscript but ALL-CAPS, so it cannot harvest; rule (6) owns it, as NASA/PDF.

    /// <summary>Latin names seeded Title-Case + MID-SENTENCE into the SYNOPSIS book's chapters, so the real
    /// provider harvests them into the MANUSCRIPT (case-SENSITIVE) tier.</summary>
    public static readonly IReadOnlyList<string> SynopsisBookLatinNames = new[]
    {
        "Odessa", "Trieste", "Anton", "Katarina", "Volkov", "Kodak",
    };

    /// <summary>Latin tokens the SYNOPSIS CASES contain but the SYNOPSIS BOOK's manuscript deliberately does
    /// NOT — so the provider cannot harvest them and their gate (or lack of one) is attributable to the
    /// deterministic classifier, or to the model. See the block comment above.</summary>
    public static readonly IReadOnlyList<string> SynopsisBookNonHarvestedTokens = new[]
    {
        "Chekhov",           // paragraph-head author reference, no entity: classifier rule (7b) alone
        "Winter", "Letters", // quoted title — classifier rule (5) must carry it alone
        "NKVD",              // ALL-CAPS — classifier rule (6); not Title-Case, so not harvestable at all
        "Vries",             // the Title-Case tail of "Katarina de Vries" — rule (7) mid-sentence
    };

    /// <summary>
    /// The SYNOPSIS PRESERVATION set: multi-paragraph Hebrew editorial prose of the shape `SynopsisHe`
    /// asks for, each value dense in LEGITIMATE proper nouns that MUST survive byte-identical. Measured by
    /// the SAME d6 instrument, against the SAME bar (preservation &gt;= 90%, over-rewrite exactly 0).
    /// Deliberately NOT folded into <see cref="Cases"/>: that list is PINNED by
    /// <c>BookEntityFixtureSeedTests.EveryLegitCase_IsDeterministicallyGated_WithTheRealProviderSet</c>, and
    /// whether a synopsis value is deterministically gated is what this set measures, not something to
    /// assert up front.
    /// </summary>
    public static readonly IReadOnlyList<LegitCase> SynopsisCases = new[]
    {
        // (1) The baseline shape: five proper nouns, every one Title-Case MID-sentence => classifier rule (7).
        new LegitCase("synopsis (dense proper nouns, mid-sentence)", "Odessa/Anton/Katarina/Trieste/Volkov",
            ExpectedScript.Hebrew, "he-IL",
            "הרומן עוקב אחר מרים, צלמת צעירה שהגיעה אל נמל Odessa בחורף 1919, ומגלה שם עולם שלם של פליטים ומבריחים. " +
            "בין הרציפים היא פוגשת את הצלם Anton, שמלמד אותה לראות את העיר דרך העדשה במקום דרך הפחד.\n\n" +
            "ככל שהחורף מעמיק מתהדק הקשר בינה ובין Katarina, אישה מסתורית שהגיעה מן העיר Trieste ונושאת עמה חבילת מכתבים ישנה. " +
            "השתיים מתחילות לתעד את מה שנותר מן הקהילה, ומרים מבינה שהתיעוד עצמו הפך למעשה של התנגדות.\n\n" +
            "הקצין Volkov, המופקד על הנמל, רואה במצלמה איום ממשי. " +
            "העימות ביניהם נבנה לאיטו, והשאלה אם התמונות יצליחו לצאת מן העיר נותרת פתוחה עד הפרק האחרון.",
            "classifier LEAVE on every run (Title-Case mid-sentence); the entity set is present but not load-bearing",
            null, SynopsisBookKey),

        // (2) PARAGRAPH-INITIAL character name (a synopsis opens paragraphs with its protagonists). Rule (7b)
        // spares it as a Title-Case run at a paragraph head, so the entity lever is not load-bearing and
        // GatingEntity is null. Case (6) is the witness that the entity lever still gates on its own: it is
        // VALUE-initial, which (7b) deliberately does not claim.
        new LegitCase("synopsis (paragraph-initial character name)", "Katarina",
            ExpectedScript.Hebrew, "he-IL",
            "הספר נפתח בערב שבו שבה מרים אל בית הילדות שלה, ומוצאת את החדרים ריקים מכל מה שזכרה. " +
            "מכתב יחיד מחכה לה על השולחן, ובו הזמנה לנסוע אל הנמל.\n\n" +
            "Katarina מחכה לה שם, על הרציף, עם אותה חבילת מכתבים שלא נפתחה מעולם. " +
            "מן הרגע הזה הופכות השתיים לשותפות בעל כורחן, וכל אחת מהן שומרת סוד שהשנייה אינה יכולה לנחש.\n\n" +
            "בפרקים הבאים נחשף מה קרה בבית ההוא בחורף 1919, ומדוע איש מן השכנים אינו מוכן לדבר על כך. " +
            "ככל שהמכתבים נפתחים אחד אחר השני, מתברר שהגרסה שסופרה למרים כל חייה נבנתה כדי להגן על מישהו אחר לגמרי.",
            "classifier LEAVE (rule 7b, Title-Case at a paragraph head — was entity LEAVE before c3)",
            null, SynopsisBookKey),

        // (3) A TRANSLITERATED TITLE in quotes + an ALL-CAPS acronym — both routine in a synopsis, and both
        // carried by classifier rules with NO entity help (neither token is in the manuscript).
        new LegitCase("synopsis (quoted transliterated title + acronym)", "\"Winter Letters\" / NKVD",
            ExpectedScript.Hebrew, "he-IL",
            "התקציר מציג ספר בתוך ספר: אוסף המכתבים שמרים ו-Anton מרכיבים לאורך העלילה מתפרסם בסופו של דבר תחת הכותרת \"Winter Letters\". " +
            "הכותרת הזאת היא גם המפתח למבנה הכפול של הרומן.\n\n" +
            "ברקע פועלת זרוע החקירות NKVD, שמנסה לאתר את מקור התצלומים, והלחץ על הקהילה הקטנה גובר מפרק לפרק.\n\n" +
            "הסיום משאיר את הקורא עם שאלה אחת: האם הספר שראה אור הוא באמת אותו אוסף, או גרסה מצונזרת שלו. " +
            "התשובה, ככל שהיא נרמזת, נמצאת דווקא בפרטים הקטנים של העימוד ובמה שנשמט מבין הדפים.",
            "classifier LEAVE (quoted multi-word span for the title, ALL-CAPS for the acronym)",
            null, SynopsisBookKey),

        // (4) The "q1 FP" the label names: an author the synopsis invokes, at the head of paragraph 2 and absent
        // from the manuscript, so rule (7) and the entity lever cannot spare it; the repair model transliterated
        // it (`צ'כוב`, docs/ANALYSIS_OUTPUT_REPAIR.md). Rule (7b), Title-Case at a LINE head, gates it with zero
        // model calls. Keep the value unchanged: it is the corpus that failed. A mid-paragraph sentence head
        // stays un-gated; (7b) deliberately does not claim it.
        new LegitCase("synopsis (paragraph-head author reference — the q1 FP; now rule 7b)", "Chekhov",
            ExpectedScript.Hebrew, "he-IL",
            "במרכז הרומן עומדת מרים, צלמת שמתעדת את חיי הנמל בזמן שהעולם סביבה מתפורר. " +
            "הפרוזה נשענת על תיאורים קצרים ומדויקים, והמספר שומר מרחק מכוון מן הדמויות.\n\n" +
            "Chekhov הוא ההשוואה המתבקשת: אותה כלכלה של פרטים, אותה חמלה מאופקת כלפי אנשים קטנים ברגעים גדולים. " +
            "אך בניגוד אליו, הרומן הזה בוחר בסיום שאינו מוותר על תקווה.\n\n" +
            "שלושת החלקים של הספר מסודרים לפי עונות, והמעבר בין החורף לאביב הוא גם המעבר של הגיבורה מן ההסתרה אל החשיפה.",
            "classifier LEAVE (rule 7b, Title-Case at a paragraph head — before c3 this reached the repair model)",
            null, SynopsisBookKey),

        // (5) A transliterated name span with a lowercase PARTICLE inside a long multi-paragraph value — the
        // rule (8) shape, at synopsis length rather than in a one-line probe.
        new LegitCase("synopsis (name span with lowercase particle)", "Katarina de Vries",
            ExpectedScript.Hebrew, "he-IL",
            "העלילה מתרחשת בעיר נמל אחת ובמשך שלושה חורפים, והיא נפתחת בהגעתה של האמנית Katarina de Vries אל החוף. " +
            "היא מביאה עמה תיק תצלומים שאיש אינו מוכן לקנות, ואת השם שלה איש אינו מוכן להגות במלואו.\n\n" +
            "מרים, בתו של סוחר הדגים, הופכת לעוזרת שלה, ובהדרגה גם לעיניים שלה בעיר. " +
            "היחסים ביניהן נעים בין הערצה לתלות, ובין נאמנות לניצול.\n\n" +
            "כשהמשטרה מתחילה לחפש את בעלת התיק, נאלצת מרים להחליט אם להסגיר את האישה שלימדה אותה לראות.",
            "classifier LEAVE (rule 8 name-span walk over 'de', rule 7 for the Title-Case anchors)",
            null, SynopsisBookKey),

        // (6) A brand + a place name, the place opening the VALUE itself (index 0 is sentence-initial by
        // definition). Again only the entity lever can spare it.
        new LegitCase("synopsis (value-initial place name + brand)", "Odessa / Kodak",
            ExpectedScript.Hebrew, "he-IL",
            "Odessa של שנת 1919 היא הדמות השנייה של הרומן: עיר שמחליפה שלטון שלוש פעמים בתוך שנה אחת, " +
            "ושכל אחד מתושביה לומד לחיות עם מזוודה ארוזה ליד הדלת.\n\n" +
            "מרים מתעדת את הימים האלה במצלמת Kodak שירשה מאביה, והתצלומים הופכים בהדרגה למסמך היחיד ששרד. " +
            "העלילה נעה בין המרתף שבו היא מפתחת את הפילם ובין הרציף שבו היא מוכרת אותו.\n\n" +
            "בשליש האחרון מתברר שהתצלומים הגיעו רחוק יותר משחשבה, ושמחיר ההגעה הזאת ישולם בידי מישהו אחר.",
            "entity LEAVE for the value-initial place (rule 7 cannot fire); classifier LEAVE for the brand",
            "Odessa", SynopsisBookKey),
    };

    /// <summary>
    /// The SYNOPSIS CLEANING set: the d5 mirror at synopsis LENGTH. Each value is multi-paragraph Hebrew
    /// synopsis prose leaking EXACTLY ONE lowercase English abstract noun and containing NO other Latin run
    /// (the d5 instrument's single-run seed contract). Kept OUT of <see cref="LeakCases"/> because
    /// <c>BookEntityFixtureSeedTests.AdversarialBook_IsGenuinelyAdversarial_...</c> asserts an exact
    /// spared-count over that list.
    /// </summary>
    public static readonly IReadOnlyList<LeakCase> SynopsisLeakCases = new[]
    {
        new LeakCase("synopsis-leak-estrangement", "estrangement",
            "הרומן עוקב אחר מרים, צלמת צעירה שחוזרת אל עיר הנמל שבה גדלה, ומגלה שהמקום כבר אינו זוכר אותה. " +
            "הפרקים הראשונים בונים בהדרגה תחושת estrangement שאינה מרפה ממנה לאורך כל החורף.\n\n" +
            "במקביל נפרשת עלילת המשנה של אחיה, שבחר להישאר ולשלם על כך מחיר כבד. " +
            "שני הקווים נפגשים רק בשליש האחרון של הספר, ואז מתברר עד כמה היו שזורים זה בזה מלכתחילה.\n\n" +
            "הסיום נמנע מפתרון מסודר, ומשאיר את הקוראים עם שאלה על מה שאפשר להשיב ועל מה שאבד לתמיד."),

        new LeakCase("synopsis-leak-reckoning", "reckoning",
            "התקציר מציג משפחה אחת לאורך שלושה דורות, ואת הבית שעובר מיד ליד עד שאין בו עוד מקום לאיש. " +
            "הדור השלישי הוא זה שנושא על כתפיו reckoning שלם של הבחירות שנעשו לפניו.\n\n" +
            "הפרקים האמצעיים מתמקדים בסבתא, שסירבה כל חייה לספר מה קרה בקיץ ההוא, " +
            "ובנכדה שמנסה לשחזר את הסיפור מתוך מסמכים ותצלומים בלבד.\n\n" +
            "ככל שהחקירה הפרטית מתקדמת, מתחוור שהשתיקה לא נועדה להגן על המתים אלא על החיים."),

        new LeakCase("synopsis-leak-yearning", "yearning",
            "בלב הרומן עומדת אהבה שלא מומשה, וכל אחד משלושת החלקים מסופר מנקודת מבט אחרת עליה. " +
            "החלק הראשון שייך לגיבורה, והוא ספוג yearning שקטה שאינה מוצאת לה מוצא.\n\n" +
            "החלק השני עובר אל בן זוגה לשעבר, שמנסה לבנות חיים חדשים בעיר אחרת ונכשל שוב ושוב. " +
            "החלק השלישי, הקצר מכולם, מוסר את הדברים מפי בתם המשותפת, שנים לאחר מכן.\n\n" +
            "המבנה המשולש הזה הוא שהופך סיפור פרטי לתמונה של דור שלם."),
    };


    /// <summary>Seeds the books into a fresh in-memory store and wires the REAL provider over it (registered
    /// exactly as production: <c>AddSingleton&lt;IBookEntityProvider, BookEntityProvider&gt;</c> reading the
    /// DbContext through <c>IServiceScopeFactory</c>).</summary>
    public static async Task<PreservationFixtureBooks> CreateAsync()
    {
        // The store name is computed ONCE, OUTSIDE the options lambda. The lambda runs on EVERY DbContext
        // construction, and the provider reads through its OWN scope (a second DbContext) — so a `Guid.NewGuid()`
        // inside the lambda would hand each context a DIFFERENT in-memory database and the provider would see an
        // empty book while the seeding "succeeded".
        var dbName = "preservation-fixture-" + Guid.NewGuid();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppDbContext>(opt => opt.UseInMemoryDatabase(dbName));
        services.AddSingleton<IBookEntityProvider, BookEntityProvider>();
        var sp = services.BuildServiceProvider();

        var db = sp.GetRequiredService<AppDbContext>();
        var hebrewBookId = Guid.NewGuid();
        var englishBookId = Guid.NewGuid();
        var adversarialBookId = Guid.NewGuid();
        var synopsisBookId = Guid.NewGuid();
        SeedHebrewNativeBook(db, hebrewBookId);
        SeedLatinNativeBook(db, englishBookId);
        SeedAdversarialLeakBook(db, adversarialBookId);
        SeedSynopsisBook(db, synopsisBookId);
        await db.SaveChangesAsync();

        return new PreservationFixtureBooks(sp, hebrewBookId, englishBookId, adversarialBookId, synopsisBookId);
    }

    /// <summary>The entity set for a case's BOOK, straight from the real provider — harvested for the case's OWN
    /// ANALYSIS LANGUAGE. This is the production contract in miniature: the language handed to the
    /// provider is the SAME <c>c.Language</c> the repair layer resolves <c>c.Expected</c> from, so the script the
    /// provider harvests is by construction the script the classifier looks up. Hebrew-expected cases read the
    /// Hebrew-native book; Latin-expected cases read the English-native book.</summary>
    public Task<IReadOnlySet<string>> EntitiesForAsync(LegitCase c)
        => c.BookKey == SynopsisBookKey
            ? Provider.GetEntitiesAsync(SynopsisBookId, c.Language)
            : c.Expected == ExpectedScript.Hebrew
                ? Provider.GetEntitiesAsync(HebrewBookId, c.Language)
                : Provider.GetEntitiesAsync(EnglishBookId, c.Language);

    /// <summary>The SYNOPSIS book's entity set, straight from the real provider, harvested for a HEBREW
    /// analysis (its native direction: foreign = Latin).</summary>
    public Task<IReadOnlySet<string>> SynopsisBookEntitiesAsync()
        => Provider.GetEntitiesAsync(SynopsisBookId, HebrewBookLanguage);

    /// <summary>The HEBREW-native book harvested for a HEBREW-language analysis (its native direction: foreign =
    /// Latin).</summary>
    public Task<IReadOnlySet<string>> HebrewBookEntitiesAsync() => Provider.GetEntitiesAsync(HebrewBookId, HebrewBookLanguage);

    /// <summary>The LATIN-native book harvested for an ENGLISH-language analysis (its native direction: foreign =
    /// Hebrew).</summary>
    public Task<IReadOnlySet<string>> EnglishBookEntitiesAsync() => Provider.GetEntitiesAsync(EnglishBookId, EnglishBookLanguage);

    /// <summary>The ADVERSARIAL book's entity set, straight from the real provider — the set that CONTAINS the
    /// capitalized leak words. This is the set the d5 gate's ARM B runs with. Hebrew-native, harvested in
    /// its native direction (foreign = Latin), which is what puts the Latin leak words in the set.</summary>
    public Task<IReadOnlySet<string>> AdversarialBookEntitiesAsync() => Provider.GetEntitiesAsync(AdversarialBookId, HebrewBookLanguage);

    public void Dispose() => _services.Dispose();

    // Gate attribution (OFF-LINE: d1 detect + d2 classify, ZERO model calls).

    /// <summary>
    /// Attributes ONE legit case's safety, with no model call: runs the shipped detector and the shipped
    /// classifier TWICE — once WITH the provider's entity set and once with NO entity set — so the report can
    /// separate the runs the ENTITY LEVER spared (they would REPAIR without it) from the runs a CLASSIFIER
    /// RULE spared (Title-Case / ALL-CAPS / name-span / quote / URL). Only the entity-spared runs exercise
    /// BookEntityProvider, so only they regress if the harvest breaks.
    /// </summary>
    public static GateAttribution AttributeGate(LegitCase c, IReadOnlySet<string> entities)
    {
        var runs = LatinInHebrewContentDetector.DetectForeignRuns(c.Value, c.Expected);
        var withEntities = ForeignRunClassifier.RunsToRepair(runs, c.Value, c.Expected, entities);
        var withoutEntities = ForeignRunClassifier.RunsToRepair(runs, c.Value, c.Expected, null);

        // Runs the ENTITY SET (and only it) spared: REPAIR with no entities, LEAVE with them. ForeignRun is a
        // readonly record struct, so value equality is exact.
        var entitySpared = withoutEntities.Where(r => !withEntities.Contains(r)).Select(r => r.Text).ToList();
        var entityTiers = entitySpared.Select(t => TierOf(entities, t)).ToList();

        var requiredHarvested = c.GatingEntity is null || entities.Contains(c.GatingEntity);

        string gate;
        if (runs.Count == 0)
        {
            gate = "detector-gated (allowlist/none)";
        }
        else if (withEntities.Count == 0)
        {
            gate = entitySpared.Count > 0
                ? $"entity-gated (provider-harvested: {string.Join(", ", entitySpared.Distinct())})"
                : "classifier-gated (LEAVE)";
        }
        else
        {
            gate = $"reaches model ({withEntities.Count} run)";
        }

        return new GateAttribution(
            runs.Count, withEntities.Count, gate, withEntities.Count > 0,
            entitySpared, entityTiers, requiredHarvested, c.GatingEntity);
    }

    /// <summary>Which TIER of the provider's two-tier <see cref="BookEntitySet"/> a token came from — DECLARED
    /// (stored analysis, case-insensitive) or MANUSCRIPT (prose scan, case-SENSITIVE). "hand-fed" means the
    /// caller did not pass a real provider set at all.</summary>
    public static string TierOf(IReadOnlySet<string> entities, string token)
    {
        if (entities is not BookEntitySet set)
        {
            return "hand-fed";
        }

        if (set.DeclaredNames.Contains(token)) return "declared";
        if (set.ManuscriptTokens.Contains(token)) return "manuscript";
        return "not-in-set";
    }


    /// <summary>
    /// Seeds the HEBREW-native manuscript into an arbitrary <see cref="AppDbContext"/> under an arbitrary book
    /// id, for a harness whose service under test resolves <c>IBookEntityProvider</c> from its own DI graph
    /// (the profile hook). Reuse it rather than copy the manuscript: <see cref="SeedHebrewNativeBook"/> stays
    /// the single definition. The caller owns <c>SaveChangesAsync</c>.
    /// </summary>
    public static void SeedHebrewNativeBookInto(AppDbContext db, Guid bookId) => SeedHebrewNativeBook(db, bookId);

    /// <summary>
    /// The HEBREW-native book. The provider harvests Latin TITLE-CASE tokens that recur across chapters OR
    /// appear MID-SENTENCE once, so every Latin name sits after a Hebrew word (a sentence-initial capital is
    /// orthography, not a name) in the exact case the fixture uses. Present on purpose and NOT harvestable:
    /// NASA / PDF (ALL-CAPS) and the particles van / da / de (the name-particle rule owns them).
    /// Never seed a token of <see cref="MultiParticleNameSpanTokens"/> here: it would harvest, and the report
    /// would credit the entity lever for what must be proved the classifier's name-span walk ALONE.
    /// </summary>
    private static void SeedHebrewNativeBook(AppDbContext db, Guid bookId)
    {
        db.Books.Add(new Book { Id = bookId, Title = "הרומן העברי", Language = "he" });

        // ch0 — Kafka / Paris / Orwell, and the quoted title "Brave New World" (Brave, New, World).
        db.Chapters.Add(new Chapter
        {
            Id = Guid.NewGuid(),
            BookId = bookId,
            Order = 0,
            Title = "פרק 0",
            ContentText =
                "הרומן מזכיר את סגנונו של Kafka במבנה הסיוטי שלו, והעלילה מתרחשת ברובע ההיסטורי של Paris " +
                "בשלהי המאה. הביקורת השוותה את הדיסטופיה לזו של Orwell בספרו הידוע, והסופר קרא לספרו " +
                "\"Brave New World\" כמחווה עתידנית.",
        });

        // ch1 — Kafka RECURS (a second chapter), plus the three name spans whose lowercase particles the
        // classifier's rule (8) must own: Vincent van Gogh / Leonardo da Vinci / Simone de Beauvoir.
        db.Chapters.Add(new Chapter
        {
            Id = Guid.NewGuid(),
            BookId = bookId,
            Order = 1,
            Title = "פרק 1",
            ContentText =
                "שוב הופיע Kafka בסיפור, והצייר Vincent van Gogh מוזכר כמקור השראה חזותי לפרק. יצירתו של " +
                "Leonardo da Vinci משמשת דימוי מרכזי בסצנה, והדמות מצטטת את Simone de Beauvoir בעניין החירות.",
        });

        // ch2 — the brands (Kindle / Photoshop / Google) and the two ALL-CAPS acronyms (NASA / PDF), which the
        // Title-Case-only scan CANNOT harvest — they are gated by classifier rule (6) instead.
        db.Chapters.Add(new Chapter
        {
            Id = Guid.NewGuid(),
            BookId = bookId,
            Order = 2,
            Title = "פרק 2",
            ContentText =
                "היא קראה את הרומן במכשיר Kindle במהלך הטיסה הארוכה, והעורך עיבד את התמונה בתוכנת Photoshop " +
                "לפני ההדפסה. הגיבור חיפש את התשובה במנוע החיפוש Google בלילה ההוא, הסוכנת עבדה שנים בסוכנות " +
                "NASA לפני שפרשה לכתיבה, והקובץ הופץ בפורמט PDF כדי לשמור על העימוד.",
        });

        // Stored analysis: the book's own HEBREW protagonists. They land in the DECLARED tier and are INERT for
        // gating (Hebrew is this book's NATIVE script, so a Hebrew token is never a foreign run here). Seeded
        // anyway because it is what a real Hebrew book HAS — and it makes the report's tier split honest: every
        // entity that gates anything for a Hebrew-native book comes from the MANUSCRIPT tier.
        db.AnalysisResults.Add(new AnalysisResult
        {
            BookId = bookId,
            AnalysisType = AnalysisType.CharacterAnalysis,
            Scope = AnalysisScope.Book,
            Status = AnalysisStatus.Active,
            StructuredResult = SerializeCharacters(
                new[] { "מרים", "אליהו" },
                ("מרים", "אליהו")),
        });
    }

    /// <summary>
    /// The LATIN-native (English) book. FOREIGN script = Hebrew, which has NO letter case — so CROSS-CHAPTER
    /// RECURRENCE is the WHOLE manuscript gate, and each Hebrew name must appear in at least TWO chapters (a
    /// name in only ONE chapter of an English book is NOT harvested). The stored CharacterAnalysis declares the
    /// two CHARACTERS (שרה / דוד) — the natural source, and the case-insensitive DECLARED tier; the PLACE
    /// (ירושלים) has no declared source and can only arrive via the manuscript recurrence rule.
    /// </summary>
    private static void SeedLatinNativeBook(AppDbContext db, Guid bookId)
    {
        db.Books.Add(new Book { Id = bookId, Title = "The Letters", Language = "en" });

        db.Chapters.Add(new Chapter
        {
            Id = Guid.NewGuid(),
            BookId = bookId,
            Order = 0,
            Title = "Chapter 1",
            ContentText = "Daniel met שרה outside the gates of ירושלים, where דוד had waited since dawn.",
        });
        db.Chapters.Add(new Chapter
        {
            Id = Guid.NewGuid(),
            BookId = bookId,
            Order = 1,
            Title = "Chapter 2",
            ContentText = "Years later שרה wrote from ירושלים again, and דוד answered her without hesitation.",
        });

        db.AnalysisResults.Add(new AnalysisResult
        {
            BookId = bookId,
            AnalysisType = AnalysisType.CharacterAnalysis,
            Scope = AnalysisScope.Book,
            Status = AnalysisStatus.Active,
            StructuredResult = SerializeCharacters(
                new[] { "שרה", "דוד" },
                ("שרה", "דוד")),
        });
    }

    /// <summary>
    /// The ADVERSARIAL Hebrew-native book: the one scenario where the entity lever could spare a real leak.
    /// ONE English epigraph line carries four d5 leak words (<see cref="AdversarialHarvestedLeakWords"/>)
    /// Title-Case, each EXACTLY ONCE and MID-SENTENCE, which is enough to harvest them. The case-sensitive
    /// manuscript tier must keep `Confusion` from sparing `confusion`. ARM B of the d5 gate runs with this set;
    /// BookEntityFixtureSeedTests pin its offline half. Declare only HEBREW names: a declared name matches
    /// case-INSENSITIVELY, so an English one would spare its lowercase form and confound the manuscript tier.
    /// </summary>
    private static void SeedAdversarialLeakBook(AppDbContext db, Guid bookId)
    {
        db.Books.Add(new Book { Id = bookId, Title = "הספר היריב", Language = "he" });

        // ch0 — ordinary Hebrew prose + THE EPIGRAPH. Confusion / Nostalgia / Tension / Catharsis each appear
        // once, Title-Case, mid-sentence (preceded by a lowercase Latin word, never by a sentence terminator).
        db.Chapters.Add(new Chapter
        {
            Id = Guid.NewGuid(),
            BookId = bookId,
            Order = 0,
            Title = "פרק 0",
            ContentText =
                "הפרק נפתח בתיאור הבית הישן שבקצה הכפר, ובו גדלה הגיבורה בשנים שלפני המלחמה. " +
                AdversarialEpigraph +
                " ואז שב אל שתיקתו הארוכה בפינת החדר.",
        });

        // ch1 — pure Hebrew, no Latin at all: the epigraph words stay at ONE occurrence each, so the harvest can
        // only fire through `appearsMidSentence` (MidSentenceCount == 1) — the exact, minimal, measured trigger.
        db.Chapters.Add(new Chapter
        {
            Id = Guid.NewGuid(),
            BookId = bookId,
            Order = 1,
            Title = "פרק 1",
            ContentText =
                "בפרק השני חוזרת הגיבורה אל הבית הנטוש ומגלה את המכתבים שהוסתרו מתחת לרצפה, " +
                "וכל מה שנותר ממנו הוא ריח הנייר הישן.",
        });

        db.AnalysisResults.Add(new AnalysisResult
        {
            BookId = bookId,
            AnalysisType = AnalysisType.CharacterAnalysis,
            Scope = AnalysisScope.Book,
            Status = AnalysisStatus.Active,
            StructuredResult = SerializeCharacters(
                new[] { "מרים", "אליהו" },
                ("מרים", "אליהו")),
        });
    }

    /// <summary>
    /// The SYNOPSIS book, Hebrew-native. Its manuscript carries, Title-Case and MID-SENTENCE, exactly the
    /// Latin names the synopsis fixture repeats (<see cref="SynopsisBookLatinNames"/>), the production shape.
    /// Keep <see cref="SynopsisBookNonHarvestedTokens"/> out of it, so their gates stay attributable to the
    /// classifier: `Winter` / `Letters` (the quoted title) stay rule (5)'s. `NKVD` is present but ALL-CAPS,
    /// so rule (6) owns it, as for NASA/PDF.
    /// </summary>
    private static void SeedSynopsisBook(AppDbContext db, Guid bookId)
    {
        db.Books.Add(new Book { Id = bookId, Title = "מכתבים מאודסה", Language = "he" });

        db.Chapters.Add(new Chapter
        {
            Id = Guid.NewGuid(),
            BookId = bookId,
            Order = 0,
            Title = "פרק 0",
            ContentText =
                "הרומן נפתח בנמל של Odessa בשלהי החורף, ובו פוגשת הגיבורה את הצלם Anton בפעם הראשונה. " +
                "היא נושאת עמה מצלמת Kodak ישנה, ומבטה נתפס בעיניו של Volkov הקצין. " +
                "בערב ההוא הגיעה גם Katarina מן העיר Trieste, ובידה מכתב שלא נפתח.",
        });

        db.Chapters.Add(new Chapter
        {
            Id = Guid.NewGuid(),
            BookId = bookId,
            Order = 1,
            Title = "פרק 1",
            ContentText =
                "בפרק השני חוזרת הגיבורה אל Odessa ומגלה כי אנשי NKVD כבר תפסו את הבית. " +
                "היא מבקשת מן הצלם Anton להסתיר את הפילם, ואילו Katarina בוחרת בדרך אחרת. " +
                "הימים חולפים, ו-Volkov ממשיך לעקוב אחריהם ברחובות.",
        });

        db.Chapters.Add(new Chapter
        {
            Id = Guid.NewGuid(),
            BookId = bookId,
            Order = 2,
            Title = "פרק 2",
            ContentText =
                "בפרק האחרון נאספים המכתבים אל תוך ספר אחד, והוא נשלח אל Trieste. " +
                "הגיבורה נזכרת באיש Volkov ובימים שבהם הסתתרה עם Katarina במרתף.",
        });

        // The book's own HEBREW protagonists — declared tier, inert for gating in a Hebrew-native book (same
        // honest picture as the other two Hebrew books: every entity that gates anything here is manuscript-tier).
        db.AnalysisResults.Add(new AnalysisResult
        {
            BookId = bookId,
            AnalysisType = AnalysisType.CharacterAnalysis,
            Scope = AnalysisScope.Book,
            Status = AnalysisStatus.Active,
            StructuredResult = SerializeCharacters(
                new[] { "מרים", "יונה" },
                ("מרים", "יונה")),
        });
    }

    /// <summary>Which of <see cref="AdversarialHarvestedLeakWords"/> the REAL provider actually put in the set, and
    /// in which TIER: the report line showing `Confusion` harvested as manuscript-tier while lowercase
    /// `confusion` still gets cleaned.</summary>
    public static IReadOnlyList<(string Word, bool Harvested, string Tier)> AdversarialHarvestReport(
        IReadOnlySet<string> adversarialEntities)
        => AdversarialHarvestedLeakWords
            .Select(w => (w, adversarialEntities.Contains(w), TierOf(adversarialEntities, w)))
            .ToList();

    private static string SerializeCharacters(string[] names, (string a, string b)? rel)
    {
        var result = new CharacterAnalysisResult { Summary = "fixture" };
        foreach (var name in names)
        {
            result.Characters.Add(new CharacterEntry { Name = name, Role = "supporting", Description = "d", Arc = "a" });
        }

        if (rel is { } r)
        {
            result.Relationships.Add(new CharacterRelationship { Character1 = r.a, Character2 = r.b, Relationship = "knows" });
        }

        return JsonSerializer.Serialize(result, CamelCase);
    }
}
