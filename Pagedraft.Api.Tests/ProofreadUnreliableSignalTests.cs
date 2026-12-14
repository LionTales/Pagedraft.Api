using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Pagedraft.Api.Data;
using Pagedraft.Api.Models;
using Pagedraft.Api.Services;
using Pagedraft.Api.Services.Ai;
using Pagedraft.Api.Services.Ai.Contracts;
using Pagedraft.Api.Services.Analysis;
using Pagedraft.Api.Services.Analysis.Hebrew;
using Xunit;

namespace Pagedraft.Api.Tests;

/// <summary>
/// On a single-call run <see cref="AnalysisResult.ProofreadResultUnreliable"/> is true only for a real
/// failure (blank output after sanitization, unrelated content, a dropped span; a chunked run also flags a
/// fallback chunk) and false for clean text, independently of
/// <see cref="AnalysisResult.ProofreadNoChangesHint"/>.
/// </summary>
public class ProofreadUnreliableSignalTests
{
    private static UnifiedAnalysisService BuildService(
        AppDbContext db,
        string llmContent,
        string inputText,
        Guid chapterId,
        Guid bookId)
    {
        var routerMock = new Mock<IAiRouter>();
        routerMock
            .Setup(r => r.CompleteAsync(It.IsAny<AiRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiResponse
            {
                Content = llmContent,
                Provider = "test-provider",
                Model = "test-model"
            });

        var contextMock = new Mock<IAnalysisContextService>();
        contextMock
            .Setup(c => c.BuildContextAsync(
                It.IsAny<AnalysisScope>(),
                chapterId,
                AnalysisType.Proofread,
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AnalysisContext
            {
                TargetText = inputText,
                Scope = AnalysisScope.Chapter,
                AnalysisType = AnalysisType.Proofread,
                BookId = bookId,
                ChapterId = chapterId,
                SceneId = null
            });

        return new UnifiedAnalysisService(
            db,
            routerMock.Object,
            new PromptFactory(),
            new SfdtConversionService(),
            Options.Create(new AiOptions()),
            NullLogger<UnifiedAnalysisService>.Instance,
            new AnalysisProgressTracker(),
            contextMock.Object,
            new SuggestionDiffService(),
            // Ktiv-male enforcement OFF so the spelling sub-check appends no suggestions of its own.
            new KtivMaleChecker(new HebrewStyleOptions { EnforceKtivMale = false }),
            new AnalysisRepairService(new Mock<IAiRouter>().Object, NullLogger<AnalysisRepairService>.Instance),
            new DynamicTermRepairService(new Mock<IAiRouter>().Object, NullLogger<DynamicTermRepairService>.Instance),
            new StubBookEntityProvider());
    }

    [Fact]
    public async Task RunAsync_Proofread_CleanText_NotUnreliable_AndNoChangesHintStillTrue()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        await using var db = new AppDbContext(options);

        var inputText = "שלום עולם. זהו טקסט לבדיקה.";
        var llmOutput = inputText; // model echoes a NON-EMPTY input => genuinely clean / no-change

        var bookId = Guid.NewGuid();
        var chapterId = Guid.NewGuid();
        var svc = BuildService(db, llmOutput, inputText, chapterId, bookId);

        var result = await svc.RunAsync(
            AnalysisScope.Chapter,
            AnalysisType.Proofread,
            chapterId,
            customPrompt: null,
            language: "he",
            jobId: null,
            ct: CancellationToken.None);

        Assert.False(result.ProofreadResultUnreliable); // clean text is trustworthy
        Assert.True(result.ProofreadNoChangesHint);      // the hint is independent of the flag
    }

    [Fact]
    public async Task RunAsync_Proofread_EmptyOutput_IsUnreliable()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        await using var db = new AppDbContext(options);

        var inputText = "שלום עולם. זהו טקסט לבדיקה.";
        var llmOutput = "   "; // blank/whitespace output => genuine failure

        var bookId = Guid.NewGuid();
        var chapterId = Guid.NewGuid();
        var svc = BuildService(db, llmOutput, inputText, chapterId, bookId);

        var result = await svc.RunAsync(
            AnalysisScope.Chapter,
            AnalysisType.Proofread,
            chapterId,
            customPrompt: null,
            language: "he",
            jobId: null,
            ct: CancellationToken.None);

        Assert.True(result.ProofreadResultUnreliable);
    }

    [Fact]
    public async Task RunAsync_Proofread_UnrelatedOutput_IsUnreliable()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        await using var db = new AppDbContext(options);

        var inputText =
            "זהו טקסט לבדיקה שמטרתו למצוא שגיאות ולהציע תיקונים באיכות גבוהה ומקיפה לאותיות ודקדוק " +
            "במהלך הקריאה כדי לוודא שהמודל אכן מתקן.";

        // Long content unrelated to the input (includes a continuation marker) => IsProofreadResultUnrelated trips.
        var llmOutput =
            "Chapter 12: The story continues with completely different content and new characters, far away from the original text.";

        var bookId = Guid.NewGuid();
        var chapterId = Guid.NewGuid();
        var svc = BuildService(db, llmOutput, inputText, chapterId, bookId);

        var result = await svc.RunAsync(
            AnalysisScope.Chapter,
            AnalysisType.Proofread,
            chapterId,
            customPrompt: null,
            language: "he",
            jobId: null,
            ct: CancellationToken.None);

        Assert.True(result.ProofreadResultUnreliable);
    }

    [Fact]
    public async Task RunAsync_Proofread_DroppedSpan_IsUnreliable()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        await using var db = new AppDbContext(options);

        // The output OMITS a contiguous middle span (a sentence plus a dialogue block) and keeps the
        // opening and closing, so the prefix similarity stays high and the output is non-empty: only the
        // dropped-content signal can catch it.
        var opening =
            "השמש שקעה מאחורי ההרים והאוויר התקרר במהירות. " +
            "דנה עמדה ליד החלון והביטה אל הרחוב הריק שמתחת. ";
        var droppedMiddle =
            "היא נזכרה בכל מה שקרה באותו יום ארוך ומתיש שבו הכול השתבש ללא תקנה. " +
            "\"אני לא מבינה איך הגענו לכאן,\" אמרה בקול חנוק, \"חשבתי שיהיה לנו די זמן להספיק הכול, " +
            "אבל הזמן פשוט אזל לנו בין האצבעות ולא נשאר דבר.\" " +
            "הוא לא ענה לה, רק הנהן בראשו לאט וסגר את הדלת אחריו בשקט גמור. ";
        var closing =
            "עכשיו, כשהלילה ירד, נותר רק להמתין ולקוות שהבוקר יביא עמו בשורה טובה יותר. " +
            "דנה נשמה עמוקות וניסתה להאמין שהכול עוד יסתדר בסופו של דבר.";

        var inputText = opening + droppedMiddle + closing;
        var llmOutput = opening + closing; // the entire middle span vanished

        var bookId = Guid.NewGuid();
        var chapterId = Guid.NewGuid();
        var svc = BuildService(db, llmOutput, inputText, chapterId, bookId);

        var result = await svc.RunAsync(
            AnalysisScope.Chapter,
            AnalysisType.Proofread,
            chapterId,
            customPrompt: null,
            language: "he",
            jobId: null,
            ct: CancellationToken.None);

        Assert.True(result.ProofreadResultUnreliable);
    }

    [Fact]
    public async Task RunAsync_Proofread_SmallReplacement_NotUnreliable()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        await using var db = new AppDbContext(options);

        // A normal proofread with one real in-place fix and the rest identical must NOT be flagged.
        var inputText =
            "השמש שקעה מאחורי ההרים והאוויר התקרר במהירות. " +
            "דנה עמדה ליד החלון והביטה אל הרחוב הריק שמתחת. " +
            "היא נזכרה בכל מה שקרה באותו יום ארוך ומתיש שבו הכול השתבש. " +
            "עכשיו, כשהלילה ירד, נותר רק להמתין ולקוות שהבוקר יביא בשורה טובה.";
        // One word changed in place (a niqqud mark added to התקרר), near-identical length.
        var llmOutput = inputText.Replace("התקרר", "התקרֵר");

        var bookId = Guid.NewGuid();
        var chapterId = Guid.NewGuid();
        var svc = BuildService(db, llmOutput, inputText, chapterId, bookId);

        var result = await svc.RunAsync(
            AnalysisScope.Chapter,
            AnalysisType.Proofread,
            chapterId,
            customPrompt: null,
            language: "he",
            jobId: null,
            ct: CancellationToken.None);

        Assert.False(result.ProofreadResultUnreliable);
    }

    /// <summary>
    /// A dropped span whose output stays above 90% of the input, so the length backstop (signal a) does
    /// not trip, must still be flagged by the contiguity check (signal b).
    /// </summary>
    [Fact]
    public async Task RunAsync_Proofread_ContiguousDeletionRun_ShortDrop_IsUnreliable()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        await using var db = new AppDbContext(options);

        // ONE contiguous clause dropped from the middle of long surrounding text. The clause is under 10%
        // of the total, so the output stays above 90% of the input and only the contiguity branch can
        // flag it.
        var before =
            "השמש שקעה מאחורי ההרים והאוויר התקרר במהירות בעוד הרוח נשבה בין העצים הגבוהים שלאורך הדרך. " +
            "דנה עמדה ליד החלון הגדול והביטה אל הרחוב הריק שמתחת אליה בזמן שהמחשבות רצו לה בראש ללא הפסקה. " +
            "היא ידעה שהיום הזה יהיה שונה מכל הימים שקדמו לו וכי שום דבר כבר לא יחזור להיות כפי שהיה פעם. " +
            "מחוץ לחלון, אורות הרחוב נדלקו אחד אחרי השני והאירו את המדרכות הרטובות מן הגשם שירד מוקדם יותר. " +
            "חתול שחור חצה את הכביש לאט, עצר לרגע באמצע, הביט סביבו בחשדנות ואז נעלם אל תוך הצללים שמעבר. " +
            "מישהו פתח חלון בבניין ממול, נשמעה מנגינה רחוקה של פסנתר, ואז הכול שב לשקט שאפף את כל השכונה. ";
        // The model omits this whole clause.
        var droppedClause =
            "הוא הביט בה בשתיקה ארוכה ומביכה ולא הצליח למצוא את המילים. ";
        var after =
            "עכשיו, כשהלילה ירד אט אט על העיר השקטה, נותר רק להמתין בסבלנות ולקוות שהבוקר יביא עמו בשורה טובה. " +
            "דנה נשמה עמוקות, עצמה את עיניה לרגע קל וניסתה להאמין בכל ליבה שהכול עוד יסתדר בסופו של דבר הטוב. " +
            "היא חשבה על כל הדרכים שהובילו אותה עד לכאן, על ההחלטות הקטנות שהצטברו לכדי גורל אחד שלם וכבד. " +
            "בחוץ המשיכה הרוח לנשוב, העלים המשיכו לרשרש, והעולם המשיך להסתובב כאילו דבר לא קרה באותו ערב. " +
            "ובכל זאת, עמוק בפנים, היא ידעה שמשהו השתנה לבלי שוב, ושמחר כבר לא יהיה דומה כלל לאתמול שחלף.";

        var inputText = before + droppedClause + after;
        var llmOutput = before + after; // only the contiguous middle clause vanished

        // Precondition: the output stays above 90% of the input, so the length backstop cannot trip.
        Assert.True(llmOutput.Length > inputText.Length * 0.9,
            $"output/input length ratio = {(double)llmOutput.Length / inputText.Length:F3} (expected > 0.9 so signal (a) does not trip)");

        var bookId = Guid.NewGuid();
        var chapterId = Guid.NewGuid();
        var svc = BuildService(db, llmOutput, inputText, chapterId, bookId);

        var result = await svc.RunAsync(
            AnalysisScope.Chapter,
            AnalysisType.Proofread,
            chapterId,
            customPrompt: null,
            language: "he",
            jobId: null,
            ct: CancellationToken.None);

        Assert.True(result.ProofreadResultUnreliable); // caught by the contiguity branch
    }

    /// <summary>
    /// Control for the contiguity check: SCATTERED legitimate deletions (doubled words spread far apart)
    /// are not offset-adjacent, so no contiguous run forms and the result stays reliable.
    /// </summary>
    [Fact]
    public async Task RunAsync_Proofread_ScatteredDeletions_NotUnreliable()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        await using var db = new AppDbContext(options);

        // Each doubled word ("מאוד מאוד", "ממש ממש", ...) is one legitimate deletion, far from the next.
        var inputText =
            "הבית היה גדול מאוד מאוד ועמד בקצה הרחוב השקט. " +
            "ילדים שיחקו בחצר ממש ממש בשמחה רבה לאורך כל היום. " +
            "אמא הכינה ארוחה טעימה טעימה במטבח החמים והנעים. " +
            "אבא קרא ספר מעניין מעניין בכורסה שליד החלון הגדול. " +
            "הכלב נבח בקול רם רם כשמישהו התקרב אל השער הברזל. " +
            "השמש זרחה בהיר בהיר על הגגות האדומים של הבתים. " +
            "ציפורים צייצו יפה יפה בין הענפים של העץ הגבוה. " +
            "הרוח נשבה קל קל והניעה את הווילון הלבן בחלון. " +
            "ריח של פרחים מתוק מתוק עלה מן הגינה הקטנה שבחוץ. " +
            "כולם הרגישו טוב טוב באותו יום קיץ נעים ושליו.";
        // Output removes the SECOND copy of each doubled word (scattered single-word deletions).
        var llmOutput = inputText
            .Replace("מאוד מאוד", "מאוד")
            .Replace("ממש ממש", "ממש")
            .Replace("טעימה טעימה", "טעימה")
            .Replace("מעניין מעניין", "מעניין")
            .Replace("רם רם", "רם")
            .Replace("בהיר בהיר", "בהיר")
            .Replace("יפה יפה", "יפה")
            .Replace("קל קל", "קל")
            .Replace("מתוק מתוק", "מתוק")
            .Replace("טוב טוב", "טוב");

        var bookId = Guid.NewGuid();
        var chapterId = Guid.NewGuid();
        var svc = BuildService(db, llmOutput, inputText, chapterId, bookId);

        var result = await svc.RunAsync(
            AnalysisScope.Chapter,
            AnalysisType.Proofread,
            chapterId,
            customPrompt: null,
            language: "he",
            jobId: null,
            ct: CancellationToken.None);

        // 10 scattered single-word deletions, none contiguous => not a dropped span => reliable.
        Assert.False(result.ProofreadResultUnreliable);

        // Fixture guard: this is a real deletion flood. Removals are counted as net-shrinking suggestions:
        // one surfaces either as a pure deletion ("מאוד " -> "") or, when the diff span also covers the
        // preceding word, as a shrinking replacement ("בקול רם" -> "בקול").
        var netRemovals = result.Suggestions.Count(s => (s.SuggestedText?.Length ?? 0) < (s.OriginalText?.Length ?? 0));
        Assert.True(netRemovals >= 8,
            $"expected ~10 scattered removals, observed {netRemovals} (control still exercises a real deletion flood)");
    }

    /// <summary>
    /// Scattered single-word deletions whose cumulative shrink EXCEEDS 10% stay reliable: the length
    /// backstop (signal a) fires only when the suggestions account for less than half of the missing
    /// characters. Short sentences push the shrink past 10% (asserted below), so (a)'s gate is reached, unlike the
    /// control above.
    /// </summary>
    [Fact]
    public async Task RunAsync_Proofread_ManyScatteredDeletions_OverTenPercentShrink_NotUnreliable()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        await using var db = new AppDbContext(options);

        // SHORT sentences, one doubled word each: removing one copy per sentence shrinks the text by over
        // 10%, while one deletion per sentence keeps them apart so no contiguous run forms.
        var inputText = string.Join(" ",
            "הבית גדול מאוד מאוד.",
            "הילד רץ ממש ממש.",
            "הארוחה טעימה טעימה.",
            "הספר מעניין מעניין.",
            "הכלב נבח רם רם.",
            "השמש זרחה בהיר בהיר.",
            "הציפור צייצה יפה יפה.",
            "הרוח נשבה קל קל.",
            "הפרח מתוק מתוק.",
            "הילד טוב טוב.");
        var llmOutput = inputText
            .Replace("מאוד מאוד", "מאוד")
            .Replace("ממש ממש", "ממש")
            .Replace("טעימה טעימה", "טעימה")
            .Replace("מעניין מעניין", "מעניין")
            .Replace("רם רם", "רם")
            .Replace("בהיר בהיר", "בהיר")
            .Replace("יפה יפה", "יפה")
            .Replace("קל קל", "קל")
            .Replace("מתוק מתוק", "מתוק")
            .Replace("טוב טוב", "טוב");

        // Precondition: the output is BELOW 90% of the input, so only the accounted-shrink test of (a)
        // keeps this reliable.
        Assert.True(llmOutput.Length < inputText.Length * 0.9,
            $"output/input length ratio = {(double)llmOutput.Length / inputText.Length:F3} (expected < 0.9 so this exercises signal (a)'s gate)");

        var bookId = Guid.NewGuid();
        var chapterId = Guid.NewGuid();
        var svc = BuildService(db, llmOutput, inputText, chapterId, bookId);

        var result = await svc.RunAsync(
            AnalysisScope.Chapter,
            AnalysisType.Proofread,
            chapterId,
            customPrompt: null,
            language: "he",
            jobId: null,
            ct: CancellationToken.None);

        // Scattered deletions account for the shrink (each is a reviewable suggestion) => signal (a) must NOT
        // fire, and they are not contiguous => signal (b) must NOT fire => reliable.
        Assert.False(result.ProofreadResultUnreliable);

        // Fixture guard: see the sibling control above for why removals are counted as net-shrinking
        // suggestions rather than strictly blank-suggestion ones.
        var netRemovals = result.Suggestions.Count(s => (s.SuggestedText?.Length ?? 0) < (s.OriginalText?.Length ?? 0));
        Assert.True(netRemovals >= 8,
            $"expected ~10 scattered removals, observed {netRemovals}");
    }

    /// <summary>
    /// A NON-blank payload that SanitizeResponse strips to nothing (CJK-only noise) is no proofread at all,
    /// so the flag keys off the SANITIZED content, not the raw response. RunWithInputAsync has no
    /// echo-fallback, so ResultText is empty, which escapes the unrelated check (short results are never
    /// judged unrelated) and the dropped-content check (empty output is skipped): only the sanitized-blank
    /// signal can catch it.
    /// </summary>
    [Fact]
    public async Task RunWithInputAsync_Proofread_NonBlankPayloadThatSanitizesToBlank_IsUnreliable()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        await using var db = new AppDbContext(options);

        var inputText = "שלום עולם. זהו טקסט לבדיקה שמכיל כמה מילים בעברית פשוטה.";
        // Non-blank raw payload that the CJK stripper removes entirely.
        var llmOutput = "你好世界你好世界你好世界你好世界";

        var bookId = Guid.NewGuid();
        var chapterId = Guid.NewGuid();
        var svc = BuildService(db, llmOutput, inputText, chapterId, bookId);

        var result = await svc.RunWithInputAsync(
            AnalysisScope.Chapter,
            AnalysisType.Proofread,
            bookId,
            chapterId,
            sceneId: null,
            inputText,
            language: "he",
            ct: CancellationToken.None);

        // Sanitization left no usable output, and nothing echoed the input back in on this path.
        Assert.True(string.IsNullOrWhiteSpace(result.ResultText));
        Assert.True(result.ProofreadResultUnreliable);
    }

    /// <summary>
    /// A thinking-model Proofread that puts its real correction AFTER a &lt;think&gt; block is reliable:
    /// StripThinkBlock keeps the post-&lt;/think&gt; answer, so the first sanitize already yields real text
    /// with valid suggestions, and a successful proofread must not be flagged.
    /// </summary>
    [Fact]
    public async Task RunAsync_Proofread_ThinkBlockThenRealCorrection_NotUnreliable_HasSuggestions()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        await using var db = new AppDbContext(options);

        var inputText = "הילד הלך לגן עם חבריו הטובים. הם שיחקו בחצר עד שעת הערב.";
        // Thinking model: reasoning inside <think>, the actual corrected text AFTER </think> (one word fixed).
        var corrected = inputText.Replace("הטובים", "היקרים");
        var llmOutput = "<think>אני בודק איות ופיסוק בקטע הזה.</think>" + corrected;

        var bookId = Guid.NewGuid();
        var chapterId = Guid.NewGuid();
        var svc = BuildService(db, llmOutput, inputText, chapterId, bookId);

        var result = await svc.RunAsync(
            AnalysisScope.Chapter,
            AnalysisType.Proofread,
            chapterId,
            customPrompt: null,
            language: "he",
            jobId: null,
            ct: CancellationToken.None);

        // The <think> reasoning is stripped, the real correction is kept => reliable, with a suggestion.
        Assert.False(result.ProofreadResultUnreliable);
        Assert.DoesNotContain("<think>", result.ResultText);
        Assert.True(result.Suggestions.Count >= 1,
            $"expected at least one suggestion from the one-word correction, observed {result.Suggestions.Count}");
    }

    /// <summary>
    /// When the recovery fallback salvages only JUNK the sanitizer still rejects (a &lt;think&gt; block of
    /// CJK noise, nothing after), the run stays unreliable: the recovered content is re-sanitized, so a
    /// non-blank recovery is not taken for a real proofread.
    /// </summary>
    [Fact]
    public async Task RunAsync_Proofread_FallbackRecoversOnlyJunk_IsUnreliable()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        await using var db = new AppDbContext(options);

        var inputText = "שלום עולם. זהו טקסט לבדיקה שמכיל כמה מילים בעברית פשוטה.";
        // <think> with CJK-only inner and nothing after </think>: the first sanitize blanks (CJK stripped),
        // the fallback salvages the raw "<think>…</think>" which ALSO sanitizes to blank => no usable output.
        var llmOutput = "<think>你好世界你好世界你好世界</think>";

        var bookId = Guid.NewGuid();
        var chapterId = Guid.NewGuid();
        var svc = BuildService(db, llmOutput, inputText, chapterId, bookId);

        var result = await svc.RunAsync(
            AnalysisScope.Chapter,
            AnalysisType.Proofread,
            chapterId,
            customPrompt: null,
            language: "he",
            jobId: null,
            ct: CancellationToken.None);

        Assert.True(result.ProofreadResultUnreliable);
    }

    /// <summary>
    /// A CLEAN chapter on the chunked path is not unreliable just because its merged output matches the
    /// input: ProofreadNoChangesHint is true while ProofreadResultUnreliable stays false. Lowering
    /// AiOptions.ProofreadChunkTargetWords sends a modest input down the chunked path, and the mocked
    /// model echoes each chunk verbatim.
    /// </summary>
    [Fact]
    public async Task RunAsync_Proofread_Chunked_CleanLongText_NotUnreliable_AndNoChangesHintTrue()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        await using var db = new AppDbContext(options);

        // Chunking is forced by lowering the chunk target below this input's word count, not by a longer text.
        var inputText =
            "השמש שקעה מאחורי ההרים והאוויר התקרר במהירות. " +
            "דנה עמדה ליד החלון והביטה אל הרחוב הריק שמתחת. " +
            "היא נזכרה בכל מה שקרה באותו יום ארוך ומתיש. " +
            "הרוח נשבה בין העצים והעלים רשרשו בשקט. " +
            "אורות הרחוב נדלקו אחד אחרי השני לאורך הדרך. " +
            "עכשיו, כשהלילה ירד, נותר רק להמתין ולקוות שהבוקר יביא בשורה טובה.";

        var wordCount = inputText.Split(new[] { ' ', '\n', '\r', '\t' }, StringSplitOptions.RemoveEmptyEntries).Length;

        var bookId = Guid.NewGuid();
        var chapterId = Guid.NewGuid();

        // Echo EACH chunk's wrapped input: StripTextToCorrectMarkers removes the [TEXT_TO_CORRECT] markers on
        // the way out, so every chunk merges back to its original text.
        var routerMock = new Mock<IAiRouter>();
        routerMock
            .Setup(r => r.CompleteAsync(It.IsAny<AiRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((AiRequest req, CancellationToken _) => new AiResponse
            {
                Content = req.InputText, // echo the (wrapped) chunk text verbatim => clean per chunk
                Provider = "test-provider",
                Model = "test-model"
            });

        var contextMock = new Mock<IAnalysisContextService>();
        contextMock
            .Setup(c => c.BuildContextAsync(
                It.IsAny<AnalysisScope>(),
                chapterId,
                AnalysisType.Proofread,
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AnalysisContext
            {
                TargetText = inputText,
                Scope = AnalysisScope.Chapter,
                AnalysisType = AnalysisType.Proofread,
                BookId = bookId,
                ChapterId = chapterId,
                SceneId = null
            });

        // Lower the chunk target below the input's word count so RunProofreadChunkedAsync is selected.
        var aiOptions = new AiOptions { ProofreadChunkTargetWords = Math.Max(1, wordCount / 3) };
        Assert.True(wordCount > aiOptions.EffectiveProofreadChunkTargetWords,
            $"input has {wordCount} words; chunk target {aiOptions.EffectiveProofreadChunkTargetWords} must be lower so chunking triggers");

        var svc = new UnifiedAnalysisService(
            db,
            routerMock.Object,
            new PromptFactory(),
            new SfdtConversionService(),
            Options.Create(aiOptions),
            NullLogger<UnifiedAnalysisService>.Instance,
            new AnalysisProgressTracker(),
            contextMock.Object,
            new SuggestionDiffService(),
            new KtivMaleChecker(new HebrewStyleOptions { EnforceKtivMale = false }),
            new AnalysisRepairService(new Mock<IAiRouter>().Object, NullLogger<AnalysisRepairService>.Instance),
            new DynamicTermRepairService(new Mock<IAiRouter>().Object, NullLogger<DynamicTermRepairService>.Instance),
            new StubBookEntityProvider());

        var result = await svc.RunAsync(
            AnalysisScope.Chapter,
            AnalysisType.Proofread,
            chapterId,
            customPrompt: null,
            language: "he",
            jobId: null,
            ct: CancellationToken.None);

        Assert.Equal("chunked", result.ModelName);          // confirms the chunked path actually ran
        Assert.True(result.ProofreadNoChangesHint);          // merged output nearly identical => no-changes hint
        Assert.False(result.ProofreadResultUnreliable);      // clean chunked chapter is NOT unreliable
    }

    /// <summary>
    /// An unreliable run stores <c>ProofreadResultUnreliable = true</c>, so History, which reloads the
    /// entity from the DB, matches the live run. The reload is AsNoTracking, so the value comes from the
    /// store and proves the column is persisted, not merely set in memory.
    /// </summary>
    [Fact]
    public async Task RunAsync_Proofread_EmptyOutput_UnreliableFlag_PersistsAcrossReload()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        await using var db = new AppDbContext(options);

        var inputText = "שלום עולם. זהו טקסט לבדיקה.";
        var llmOutput = "   "; // blank/whitespace output => genuine failure => unreliable

        var bookId = Guid.NewGuid();
        var chapterId = Guid.NewGuid();
        var svc = BuildService(db, llmOutput, inputText, chapterId, bookId);

        var result = await svc.RunAsync(
            AnalysisScope.Chapter,
            AnalysisType.Proofread,
            chapterId,
            customPrompt: null,
            language: "he",
            jobId: null,
            ct: CancellationToken.None);

        Assert.True(result.ProofreadResultUnreliable); // set on the live run

        var reloaded = await db.AnalysisResults
            .AsNoTracking()
            .FirstAsync(r => r.Id == result.Id);

        Assert.True(reloaded.ProofreadResultUnreliable); // survived the round-trip => persisted
    }

    /// <summary>
    /// A reliable (clean) Proofread run reloads as <c>ProofreadResultUnreliable = false</c>.
    /// </summary>
    [Fact]
    public async Task RunAsync_Proofread_CleanText_ReliableFlag_PersistsAsFalseAcrossReload()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        await using var db = new AppDbContext(options);

        var inputText = "שלום עולם. זהו טקסט לבדיקה.";
        var llmOutput = inputText; // non-empty echo => genuinely clean => reliable

        var bookId = Guid.NewGuid();
        var chapterId = Guid.NewGuid();
        var svc = BuildService(db, llmOutput, inputText, chapterId, bookId);

        var result = await svc.RunAsync(
            AnalysisScope.Chapter,
            AnalysisType.Proofread,
            chapterId,
            customPrompt: null,
            language: "he",
            jobId: null,
            ct: CancellationToken.None);

        Assert.False(result.ProofreadResultUnreliable);

        var reloaded = await db.AnalysisResults
            .AsNoTracking()
            .FirstAsync(r => r.Id == result.Id);

        Assert.False(reloaded.ProofreadResultUnreliable); // persisted default holds
    }

    // Unit tests of ProofreadDroppedContent. Where input and output are the same string, the length
    // backstop (signal a) cannot fire and only the contiguity branch (b) is exercised.
    private static AnalysisSuggestion Deletion(int start, int end) =>
        new() { StartOffset = start, EndOffset = end, SuggestedText = string.Empty, OriginalText = new string('x', end - start) };

    [Fact]
    public void ProofreadDroppedContent_ManyTinyContiguousDeletions_NotFlagged()
    {
        // 8 offset-adjacent pure deletions (bunched ktiv-male and punctuation micro-edits) form one run but
        // remove only 17 chars, under the deleted-char floor, across a 24-char span: not a dropped passage.
        var text = new string('א', 500);
        var deletions = new[]
        {
            Deletion(10, 12), Deletion(13, 15), Deletion(16, 18), Deletion(19, 22),
            Deletion(23, 25), Deletion(26, 28), Deletion(29, 31), Deletion(32, 34),
        };

        Assert.False(UnifiedAnalysisService.ProofreadDroppedContent(text, text, deletions));
    }

    [Fact]
    public void ProofreadDroppedContent_ContiguousRunDeletingSubstantialText_Flagged()
    {
        // A dropped clause: 8 offset-adjacent word deletions removing 48 chars, past the deleted-char floor.
        var text = new string('א', 500);
        var deletions = new[]
        {
            Deletion(10, 16), Deletion(17, 23), Deletion(24, 30), Deletion(31, 37),
            Deletion(38, 44), Deletion(45, 51), Deletion(52, 58), Deletion(59, 65),
        };

        Assert.True(UnifiedAnalysisService.ProofreadDroppedContent(text, text, deletions));
    }

    [Fact]
    public void ProofreadDroppedContent_SingleWideDeletionSpan_Flagged()
    {
        // A single pure deletion covering a wide span (>= 60 chars) is a dropped passage regardless of count.
        var text = new string('א', 500);
        var deletions = new[] { Deletion(100, 175) };

        Assert.True(UnifiedAnalysisService.ProofreadDroppedContent(text, text, deletions));
    }

    [Fact]
    public void ProofreadDroppedContent_SingleNarrowDeletion_NotFlagged()
    {
        // One short deletion is a normal in-place edit, not an omission.
        var text = new string('א', 500);
        var deletions = new[] { Deletion(100, 130) };

        Assert.False(UnifiedAnalysisService.ProofreadDroppedContent(text, text, deletions));
    }

    [Fact]
    public void ProofreadDroppedContent_DuplicatedSentenceRemoved_NotFlagged()
    {
        // Removing an accidentally duplicated sentence is a legitimate correction that by size looks like a
        // dropped passage (one wide contiguous deletion). The surviving twin in the OUTPUT is what separates
        // de-duplication from content loss.
        const string sentence = "נעמי הביטה החוצה, אל הרחוב הרטוב, וחשבה על כל מה שלא נאמר. ";
        var input = "הם ישבו בבית-הקפה שליד מגדל השעון. " + sentence + sentence + "בחוץ ירד גשם קל.";
        var output = "הם ישבו בבית-הקפה שליד מגדל השעון. " + sentence + "בחוץ ירד גשם קל.";
        var start = input.IndexOf(sentence, StringComparison.Ordinal);

        var deletions = new[]
        {
            new AnalysisSuggestion
            {
                StartOffset = start,
                EndOffset = start + sentence.Length,
                SuggestedText = string.Empty,
                OriginalText = sentence
            }
        };

        Assert.False(UnifiedAnalysisService.ProofreadDroppedContent(input, output, deletions));
    }

    [Fact]
    public void ProofreadDroppedContent_DuplicatedSpanWithLineBreak_NotFlagged()
    {
        // A MULTI-PARAGRAPH duplicate carries a hard line break. OriginalText comes off the diff already
        // NORMALIZED (\n collapsed to a space) while the raw output keeps the break, so both sides must be
        // normalized before the containment test or the de-duplication exemption never applies.
        const string rawSpan = "נעמי הביטה החוצה, אל הרחוב הרטוב.\nהיא חשבה על כל מה שלא נאמר בחדר ההוא. ";
        var normalizedSpan = rawSpan.Replace("\n", " ");
        var input = "הם ישבו בבית-הקפה שליד מגדל השעון. " + rawSpan + rawSpan + "בחוץ ירד גשם קל.";
        var output = "הם ישבו בבית-הקפה שליד מגדל השעון. " + rawSpan + "בחוץ ירד גשם קל.";
        var start = input.IndexOf(rawSpan, StringComparison.Ordinal);

        var deletions = new[]
        {
            new AnalysisSuggestion
            {
                StartOffset = start,
                EndOffset = start + rawSpan.Length,
                SuggestedText = string.Empty,
                // As produced by the diff: normalized, line break already collapsed to a space.
                OriginalText = normalizedSpan
            }
        };

        Assert.False(UnifiedAnalysisService.ProofreadDroppedContent(input, output, deletions));
    }

    [Fact]
    public void ProofreadDroppedContent_UniqueSentenceDropped_StillFlagged()
    {
        // Control for the de-duplication exemption: a dropped sentence that does NOT survive anywhere in
        // the output is real content loss and must still be flagged.
        const string dropped = "הוא הביט בה בשתיקה ארוכה ולא מצא את המילים. ";
        var input = "הם ישבו בבית-הקפה שליד מגדל השעון. " + dropped + "בחוץ ירד גשם קל.";
        var output = "הם ישבו בבית-הקפה שליד מגדל השעון. " + "בחוץ ירד גשם קל.";
        var start = input.IndexOf(dropped, StringComparison.Ordinal);

        var deletions = new[]
        {
            new AnalysisSuggestion
            {
                StartOffset = start,
                EndOffset = start + dropped.Length,
                SuggestedText = string.Empty,
                OriginalText = dropped
            }
        };

        Assert.True(UnifiedAnalysisService.ProofreadDroppedContent(input, output, deletions));
    }
}
