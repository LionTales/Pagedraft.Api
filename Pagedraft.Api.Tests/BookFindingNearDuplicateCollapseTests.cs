using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Logging;
using Pagedraft.Api.Models;
using Pagedraft.Api.Services.Analysis;
using Xunit;

namespace Pagedraft.Api.Tests;

/// <summary>
/// The dedup key is a SHA-256 of the exact rationale, so it cannot absorb the model RE-WORDING one finding;
/// <see cref="NearDuplicateCollapser"/> is the pass that does.
///
/// The gold set below is 20 real rationales, verbatim, from one book's BookFinding rows (20 distinct dedup keys,
/// 10 real findings). The thresholds are tuned against it and against the real rows of book A63A6E02 further
/// down, and these tests fence that tuning. The short strings that exercise the normalizer, the short-rationale
/// guard and the tie-break mechanics are synthetic.
/// </summary>
public class BookFindingNearDuplicateCollapseTests
{
    // tone: ONE finding (rapid shift from excitement to painful drama) emitted FOUR times.
    private const string ToneA = "המעבר המהיר מאווירת ריגוש וביטחון עצמי לדרמה כואבת ומלומלת יוצר מתח ספרותי משמעותי."; // sev 2
    private const string ToneB = "המעבר המהיר מאווירת ריגוש לדרמה כואבת יוצר מתח ספרותי משמעותי.";                        // sev 1
    private const string ToneC = "המעבר בין אווירת ריגוש לדרמה כואבת מחזק את המתח הסיפורי לאורך העלילה.";                 // sev 1
    private const string ToneD = "השינוי באווירה מריגוש לדרמה כואבת מחזק את המתח הסיפורי.";                                // sev 1

    // character: Morgan's arc, emitted twice; the second is a strict SUPERSET (one adjective added: "ומרשימה").
    private const string MorganShort = "מורגן מציג קשת דמויות ברורה של התמודדות עם פחד וניסיון להתגבר עליו באופן עצמאי.";
    private const string MorganLong = "מורגן מציג קשת דמויות ברורה ומרשימה של התמודדות עם פחד וניסיון להתגבר עליו באופן עצמאי.";

    // theme: physical healing vs the unfixable psychological break, emitted twice ("הניכר" inserted).
    private const string HealingShort = "הטקסט מצליח להמחיש את המרחק שבין ריפוי פיזי לבין השבר הנפשי שאינו ניתן לתיקון.";
    private const string HealingLong = "הטקסט מצליח להמחיש את המרחק הניכר בין ריפוי פיזי לבין השבר הנפשי שאינו ניתן לתיקון.";

    // theme: fear as a physical/spiritual force, emitted twice at DIFFERENT severities (1 and 3).
    private const string FearSev1 = "התמה של הפחד ככוח פיזי ורוחני מודגשת היטב דרך המורחת של מירנדה והפציעה של מורגן.";
    private const string FearSev3 = "התמה של הפחד ככוח פיזי ורוחני המשתק את הגוף והנפש מודגשת היטב דרך פציעותיהם של מורגן ומירנדה.";

    // theme: a DIFFERENT finding that also talks about fear as a force. Against FearSev1 (0.273) it is the closest
    // DISTINCT pair in the gold set, so it is the precision fence for the threshold.
    private const string BookFear = "הספר בונה תמטיות חזקות סביב הפחד ככוח משותט והגבול שבין הכוח הפיזי לחוזקה הנפשית.";

    // character: Mitran's silence (x2), and the Tanari/Mitran contrast (x2): two DIFFERENT findings.
    private const string SilenceA = "השתיקה של מיטרן בסוף הפרק מעוררת סוגיה על תפקידו כמטפל ועל המצוקה האישית שלו.";     // sev 2
    private const string SilenceB = "שתיקתו של מיטרן מעוררת סוגיות עמוקות על תפקידו כמטפל ועל המצוקה האישית שלו.";        // sev 1
    private const string ContrastA = "הניגודיות בין המנהיגות הקרה של טנארי לבין הסבל האישי של מיטרן יוצרת עומק לדמויות."; // sev 1
    private const string ContrastB = "הניגודיות בין המנהיגות הקרה והאדישה של טנארי לבין הסבל האישי והמוסרי של מיטרן מעמיקה את הדרמה."; // sev 2

    // theme: Tanari embodies the price of leadership, emitted twice ("הדמות של" → "דמותו של", "המחיר הכבד").
    private const string TanariA = "הדמות של טנארי ממחישה את נושא אחריות המנהיגות והמחיר של בחירות קשות.";
    private const string TanariB = "דמותו של טנארי ממחישה את נושא אחריות המנהיגות והמחיר הכבד של בחירות קשות.";

    // plot: Mitran's involvement with Miranda, the same finding heavily re-worded (0.636).
    private const string PlotA = "המצוקה של מירנדה מעוררת שאלות על תפקידו של מיטרן כמגן לעומת המשימה המוטלת עליו.";
    private const string PlotB = "המעורבות של מיטרן במצבה של מירנדה מעוררת שאלות על תפקידו כמגן או כמשתמע בזכות המשימה.";

    private const string Continuity = "המבנה של המבחן משמש ככלי לחתירה על גבולות האחריות והמוסר של מנהיגות.";

    /// <summary>Builds a candidate exactly as the build pipeline would: the dedup key is the REAL one, derived
    /// from (dimension, resolved order, rationale), so the survivor tie-break sees production values.</summary>
    private static NearDuplicateCollapser.Candidate Candidate(string dimension, int severity, string rationale, int? order)
        => new(
            new BookFinding
            {
                Dimension = dimension,
                Severity = severity,
                Rationale = rationale,
                Verdict = "keep",
                Status = "open",
                DedupKey = BookFinding.ComputeDedupKey(dimension, order, rationale),
            },
            order);

    private static List<string> Rationales(IEnumerable<BookFinding> findings) => findings.Select(f => f.Rationale).ToList();

    [Fact]
    public void Collapse_FourRealTuneVariantsOfOneFinding_CollapseToOne()
    {
        // The user-visible symptom: FOUR rows in the tone dimension, all saying the excitement gives way to
        // painful drama. Four distinct dedup keys, so the exact-key dedup let all four through.
        var candidates = new[]
        {
            Candidate("tone", 2, ToneA, 0),
            Candidate("tone", 1, ToneB, 0),
            Candidate("tone", 1, ToneC, 0),
            Candidate("tone", 1, ToneD, 0),
        };
        Assert.Equal(4, candidates.Select(c => c.Finding.DedupKey).Distinct().Count()); // premise: exact dedup is helpless

        var kept = NearDuplicateCollapser.Collapse(candidates);

        Assert.Single(kept);
        Assert.Equal(ToneA, kept[0].Rationale); // the severity-2 variant (see the survivor-rule tests)
    }

    [Fact]
    public void Collapse_RealCharacterPair_OneWordAdded_CollapsesToOne()
    {
        // "קשת דמויות ברורה" vs "קשת דמויות ברורה ומרשימה": a strict SUPERSET, the containment half of the metric.
        var kept = NearDuplicateCollapser.Collapse(new[]
        {
            Candidate("character", 1, MorganShort, 0),
            Candidate("character", 1, MorganLong, 0),
        });

        Assert.Single(kept);
        Assert.Equal(MorganLong, kept[0].Rationale);
    }

    [Fact]
    public void Collapse_RealThemePair_OneWordAdded_CollapsesToOne()
    {
        // "את המרחק שבין" vs "את המרחק הניכר בין".
        var kept = NearDuplicateCollapser.Collapse(new[]
        {
            Candidate("theme", 1, HealingShort, 0),
            Candidate("theme", 1, HealingLong, 0),
        });

        Assert.Single(kept);
        Assert.Equal(HealingLong, kept[0].Rationale);
    }

    [Fact]
    public void Collapse_TheWholeGoldSet_TwentyRealRows_CollapseToTenRealFindings()
    {
        // All 20 gold rows, in the dimensions the model filed them under; the book has one chapter, so every row
        // resolves to order 0. 20 rows → 10 real findings.
        var kept = NearDuplicateCollapser.Collapse(GoldSet());

        Assert.Equal(10, kept.Count);
        Assert.Equal(1, kept.Count(f => f.Dimension == "continuity"));
        Assert.Equal(1, kept.Count(f => f.Dimension == "tone"));   // 4 → 1
        Assert.Equal(1, kept.Count(f => f.Dimension == "plot"));   // 2 → 1
        Assert.Equal(3, kept.Count(f => f.Dimension == "character")); // 6 → 3 (silence, contrast, Morgan)
        Assert.Equal(4, kept.Count(f => f.Dimension == "theme"));  // 7 → 4 (Tanari, fear, healing, + the DISTINCT BookFear)
    }

    private static List<NearDuplicateCollapser.Candidate> GoldSet() => new()
    {
        Candidate("continuity", 2, Continuity, 0),
        Candidate("theme", 1, TanariA, 0),
        Candidate("tone", 2, ToneA, 0),
        Candidate("plot", 2, PlotA, 0),
        Candidate("theme", 1, TanariB, 0),
        Candidate("character", 2, SilenceA, 0),
        Candidate("tone", 1, ToneB, 0),
        Candidate("character", 1, SilenceB, 0),
        Candidate("theme", 1, FearSev1, 0),
        Candidate("plot", 2, PlotB, 0),
        Candidate("character", 1, ContrastA, 0),
        Candidate("tone", 1, ToneC, 0),
        Candidate("theme", 3, FearSev3, 0),
        Candidate("character", 2, ContrastB, 0),
        Candidate("theme", 1, BookFear, 0),
        Candidate("tone", 1, ToneD, 0),
        Candidate("character", 1, MorganShort, 0),
        Candidate("theme", 1, HealingShort, 0),
        Candidate("character", 1, MorganLong, 0),
        Candidate("theme", 1, HealingLong, 0),
    };

    [Fact]
    public void Collapse_DistinctFindingsInTheSameDimensionAndChapter_AreAllKept()
    {
        // Three real theme findings and three real character findings from the same book, same chapter. A
        // threshold that collapses everything is not a fix: it silently DELETES findings.
        var kept = NearDuplicateCollapser.Collapse(new[]
        {
            Candidate("theme", 1, FearSev1, 0),
            Candidate("theme", 1, BookFear, 0),      // closest distinct pair in the gold set (0.273)
            Candidate("theme", 1, HealingShort, 0),
            Candidate("character", 2, SilenceA, 0),
            Candidate("character", 1, ContrastA, 0),
            Candidate("character", 1, MorganShort, 0),
        });

        Assert.Equal(6, kept.Count);
    }

    [Fact]
    public void Similarity_TheMarginBetweenTheClosestTrueDupeAndTheClosestDistinctPair_StraddlesTheThreshold()
    {
        // The tuning evidence, asserted. A normalization change that narrows this margin fails HERE; the collapse
        // counts above would still pass long after the margin had gone.
        var closestTrueDupe = NearDuplicateCollapser.Similarity(          // the most-reworded tone variant vs its survivor
            NearDuplicateCollapser.ContentTokens(ToneA),
            NearDuplicateCollapser.ContentTokens(ToneC));
        var closestDistinctPair = NearDuplicateCollapser.Similarity(      // two DIFFERENT theme findings, both about fear
            NearDuplicateCollapser.ContentTokens(FearSev1),
            NearDuplicateCollapser.ContentTokens(BookFear));

        Assert.True(closestTrueDupe >= NearDuplicateCollapser.DefaultThreshold,
            $"true near-dupe scored {closestTrueDupe:0.000}, below the {NearDuplicateCollapser.DefaultThreshold} threshold");
        Assert.True(closestDistinctPair < NearDuplicateCollapser.DefaultThreshold,
            $"distinct pair scored {closestDistinctPair:0.000}, at/above the {NearDuplicateCollapser.DefaultThreshold} threshold");

        // The exact numbers too, as Similarity_TheCrossDimensionMargin does: the threshold checks alone would pass
        // while a normalization change eroded the margin to a hair; pinned scores fail on ANY drift.
        Assert.Equal(0.600, closestTrueDupe, 3);
        Assert.Equal(0.273, closestDistinctPair, 3);

        // The measured window on the real data is (0.273, 0.600]; keep a visible floor under the margin so a
        // change that merely *squeaks* past the two assertions above still fails loudly.
        Assert.True(closestTrueDupe - closestDistinctPair > 0.2,
            $"margin collapsed to {closestTrueDupe - closestDistinctPair:0.000} (true={closestTrueDupe:0.000}, distinct={closestDistinctPair:0.000})");
    }

    [Fact]
    public void Collapse_SameRationaleUnderDifferentChapterOrders_DoesNotCollapse()
    {
        // The SAME sentence about chapter 3 and about chapter 7 is TWO findings. Bucketing on the resolved order
        // is what keeps them apart; collapsing them would silently drop a real, correctly anchored finding.
        var kept = NearDuplicateCollapser.Collapse(new[]
        {
            Candidate("tone", 2, ToneA, 3),
            Candidate("tone", 2, ToneA, 7),
        });

        Assert.Equal(2, kept.Count);
    }

    [Fact]
    public void Collapse_NoAnchorFinding_FoldsIntoTheChapterZeroFinding_ThoughTheirKeysStillDiffer()
    {
        // Chapter 0 is a REAL, anchored chapter (orders are 0-based, not a sentinel), so a book-wide copy of the
        // same finding folds INTO it, exactly as it would into chapter 9.
        var noAnchor = Candidate("tone", 2, ToneA, null); // book-wide
        var chapterZero = Candidate("tone", 2, ToneA, 0); // first chapter

        var kept = NearDuplicateCollapser.Collapse(new[] { noAnchor, chapterZero });

        var survivor = Assert.Single(kept);
        Assert.Same(chapterZero.Finding, survivor); // the ANCHORED copy survives; the user keeps the chapter link.

        // The two still hash to DIFFERENT dedup keys: a shared key would drop one row arbitrarily, possibly the
        // navigable chapter-0 copy, while the fold reduces them to one by a rule that keeps the anchored copy.
        Assert.NotEqual(
            BookFinding.ComputeDedupKey("tone", null, ToneA),
            BookFinding.ComputeDedupKey("tone", 0, ToneA));

        // ...and two BOOK-WIDE re-wordings of one finding still collapse with each other.
        var bookWide = NearDuplicateCollapser.Collapse(new[]
        {
            Candidate("tone", 2, ToneA, null),
            Candidate("tone", 1, ToneC, null),
        });
        Assert.Single(bookWide);
    }

    // The cross-bucket fold: the windowed engine can emit one finding twice with DIFFERENT anchors, which no
    // (dimension, resolved order) bucket compares. Fold a book-wide copy into an anchored one; never merge two
    // copies anchored to different real chapters (a silent delete). The pairs below are real rows of A63A6E02.

    // The 7 real cross-bucket pairs (book-wide copy, anchored copy, the chapter the anchored copy names).
    // Similarities, in order: 0.889, 0.750, 0.857, 0.889, 1.000, 0.889, 0.917, all far above the 0.45 threshold.
    private static readonly (string Dimension, string NoAnchor, string Anchored, int Order)[] RealCrossBucketPairs =
    {
        ("character",
            "דמותה של מררה מוסיפה רובד רגשי חשוב דרך דאגה שאינה מתבטאת.",
            "הדמות של מררה מוסיפה רובד רגשי חשוב; הדאגה שלה שאינה מתבטאת יוצרת עומק ומתח פנימי.", 1),
        ("character",
            "התפתחותה של תמר מתוך שתיקה אל מעורבות פעילה וקבלת אחריות מהווה עמוד שדרה רגשי חזק.",
            "התפתחותה של תמר מתוך שתיקה וערפל זכרון אל מעורבות פעילה וקבלת אחריות היא חזקה מרכזית.", 0),
        ("continuity",
            "המצב הפיזי של דניאל נשמר בעקביות לאורך הפרקים.",
            "המצב הפיזי של דניאל (חוסר שינה ושימוש במונח 'כרגיל') נשמר בעקביות בין הפרקים.", 1),
        ("theme",
            "השילוב בין המדע הגיאולוגי לבין הזיכרון האישי יוצר עומק פואטי ומשמעותי המעניק לספר את ייחודו.",
            "השילוב בין המדע (תדרים) לבין הזיכרון האישי יוצר עומק פואטי ומשמעותי.", 2),
        ("theme",
            "שימוש בחוסר שינה ככלי לתיאור הבידוד של דניאל מחזק את נושא המרחק מהסביבה.",
            "השימוש בחוסר שינה ככלי לתיאור המרחק בין דניאל לסביבתו המיידית מחזק את נושא הבידוד.", 1),
        ("tone",
            "המעבר בין המציאות הפיזית של דניאל לבין עולם הכתיבה של הסופר הוא חד מדי.",
            "המעבר בין המציאות הפיזית של דניאל לבין עולם הכתיבה של הסופר הוא חד מאוד; כדאי לשקול מעבר רעיוני חלק יותר.", 2),
        ("tone",
            "השימוש בשפה פואטית לתיאור המדבר והאבן כחומר חי מעניק לטקסט עושר רגשי ומרחב ייחודי.",
            "השימוש בשפה פואטית כדי לתאר את המדבר והאבן כחומר חי מעניק לטקסט עושר רגשי.", 4),
    };

    // A real THEME and a real CONTINUITY rationale that A63A6E02 persisted BYTE-IDENTICALLY twice, once book-wide
    // and once anchored (theme at order 9, continuity at order 12). The dedup key hashes the primary order with
    // the text, so identical prose under a different order is two keys and two rows; only the fold sees these.
    private const string ByteIdenticalTheme = "המעבר מזיכרון אישי לזיכרון קולקטיבי (יומן של כולם) מעניק לסוף הספר משמעות רחבה.";
    private const string ByteIdenticalContinuity = "המעבר בין עולם נווה-חול לבין המרחב של הנמל יוצר תחושת ניתוק פיזי שדורשת חיבור טוב יותר.";

    [Fact]
    public void Collapse_ByteIdenticalRationale_NoAnchorAndOrderNine_CollapsesToOneAnchoredRow()
    {
        var noAnchor = Candidate("theme", 2, ByteIdenticalTheme, null);
        var anchored = Candidate("theme", 2, ByteIdenticalTheme, 9);

        // PREMISE: the two dedup keys DIFFER even though the prose is byte-identical, because the key hashes the
        // primary chapter order alongside the text. This is why the exact-key dedup persisted both rows.
        Assert.NotEqual(noAnchor.Finding.DedupKey, anchored.Finding.DedupKey);

        var kept = NearDuplicateCollapser.Collapse(new[] { noAnchor, anchored });

        var survivor = Assert.Single(kept);
        Assert.Same(anchored.Finding, survivor); // ANCHORED survives → the user keeps the chapter-9 link.
    }

    [Fact]
    public void Collapse_ByteIdenticalRationale_NoAnchorAndOrderTwelve_CollapsesToOneAnchoredRow()
    {
        var noAnchor = Candidate("continuity", 2, ByteIdenticalContinuity, null);
        var anchored = Candidate("continuity", 2, ByteIdenticalContinuity, 12);
        Assert.NotEqual(noAnchor.Finding.DedupKey, anchored.Finding.DedupKey);

        var kept = NearDuplicateCollapser.Collapse(new[] { noAnchor, anchored });

        var survivor = Assert.Single(kept);
        Assert.Same(anchored.Finding, survivor);
    }

    [Fact]
    public void Collapse_TheSevenRealCrossBucketPairsFromBookA63A6E02_EachFoldIntoTheirAnchoredCopy()
    {
        // 14 rows the user sees, which are 7 findings.
        var candidates = new List<NearDuplicateCollapser.Candidate>();
        foreach (var (dimension, noAnchor, anchored, order) in RealCrossBucketPairs)
        {
            candidates.Add(Candidate(dimension, 1, noAnchor, null));
            candidates.Add(Candidate(dimension, 1, anchored, order));
        }

        var kept = NearDuplicateCollapser.Collapse(candidates);

        Assert.Equal(7, kept.Count);
        // EVERY survivor is the ANCHORED copy: not one finding lost its chapter link to the fold.
        foreach (var (_, _, anchored, _) in RealCrossBucketPairs)
            Assert.Contains(kept, f => f.Rationale == anchored);
        foreach (var (_, noAnchor, _, _) in RealCrossBucketPairs)
            Assert.DoesNotContain(kept, f => f.Rationale == noAnchor);
    }

    [Fact]
    public void MayFold_TwoDifferentRealChapters_ReturnsFalse()
    {
        // The different-real-chapters fence lives in pass 1's bucket key, pass 2's structure and MayFold (the
        // one pass 3 calls). The Collapse tests mostly pin the first two, so this pins MayFold directly: a
        // permissive "simplification" goes red here even if every bucket-level test stays green.
        Assert.False(NearDuplicateCollapser.MayFold(3, 9));
        Assert.False(NearDuplicateCollapser.MayFold(0, 1)); // chapter 0 is a real chapter, not a sentinel

        // The permissive cases, pinned alongside so an edit cannot satisfy the assertions above by making MayFold
        // refuse everything.
        Assert.True(NearDuplicateCollapser.MayFold(null, 9));  // one side book-wide: the wildcard
        Assert.True(NearDuplicateCollapser.MayFold(5, 5));     // same real chapter: pass 1's own bucket
        Assert.True(NearDuplicateCollapser.MayFold(null, null)); // both book-wide
    }

    [Fact]
    public void Collapse_TwoCopiesAnchoredToDifferentRealChapters_NeverFold_EvenWhenByteIdentical()
    {
        // "The pacing drags" about chapter 3 and about chapter 9 may be two distinct findings, and a false merge
        // SILENTLY DELETES one, which is worse than the visible duplicate it would cure. So the fence holds even
        // at similarity 1.000; only a book-wide copy is ever merged into an anchored one.
        var chapterThree = Candidate("theme", 2, ByteIdenticalTheme, 3);
        var chapterNine = Candidate("theme", 3, ByteIdenticalTheme, 9);

        var kept = NearDuplicateCollapser.Collapse(new[] { chapterThree, chapterNine });

        Assert.Equal(2, kept.Count);
        Assert.Contains(kept, f => ReferenceEquals(f, chapterThree.Finding));
        Assert.Contains(kept, f => ReferenceEquals(f, chapterNine.Finding));

        // ...and adding a BOOK-WIDE copy of the same text does not licence merging the two anchored ones. The
        // book-wide copy folds into exactly ONE of them (deterministically, the better target under the survivor
        // ordering); BOTH anchored findings survive.
        var bookWide = Candidate("theme", 1, ByteIdenticalTheme, null);
        var threeWay = NearDuplicateCollapser.Collapse(new[] { bookWide, chapterThree, chapterNine });

        Assert.Equal(2, threeWay.Count);
        Assert.Contains(threeWay, f => ReferenceEquals(f, chapterThree.Finding));
        Assert.Contains(threeWay, f => ReferenceEquals(f, chapterNine.Finding));
        Assert.DoesNotContain(threeWay, f => ReferenceEquals(f, bookWide.Finding));
    }

    [Fact]
    public void Collapse_CrossBucketFold_NeverCrossesDimensions_AtTheWithinDimensionThreshold()
    {
        // The cross-dimension precision fence: a real A63A6E02 pair (the world shifting from Neve-Hol to the
        // harbour) under CONTINUITY and PLOT. They are TWO findings and score 0.818, so dropping the dimension
        // from the bucket key, or using 0.45 across dimensions, would silently delete one; at 0.90 they stay split.
        Assert.True(
            NearDuplicateCollapser.Similarity(
                NearDuplicateCollapser.ContentTokens(RealDistinctContinuity),
                NearDuplicateCollapser.ContentTokens(RealDistinctPlot)) >= NearDuplicateCollapser.DefaultThreshold,
            "premise: at the WITHIN-dimension threshold these two would merge — the cross-dimension cut-off is what keeps them apart");

        // MayFold permits it (one copy is book-wide) and the text is close, so the near-identity threshold is the
        // only thing keeping this finding.
        Assert.True(NearDuplicateCollapser.MayFold(null, 12));

        var kept = NearDuplicateCollapser.Collapse(new[]
        {
            Candidate("continuity", 2, RealDistinctContinuity, null),
            Candidate("plot", 2, RealDistinctPlot, 12),
        });

        Assert.Equal(2, kept.Count);
        Assert.Contains(kept, f => f.Dimension == "continuity" && f.Rationale == RealDistinctContinuity);
        Assert.Contains(kept, f => f.Dimension == "plot" && f.Rationale == RealDistinctPlot);
    }

    [Fact]
    public void Collapse_CrossBucketFold_ObeysTheShortRationaleGuard()
    {
        // MinContentTokens applies ACROSS buckets exactly as it does within one: "the pacing is too slow" and
        // "the pacing is too fast" mean OPPOSITE things and share 2 of 3 content tokens, so no threshold can tell
        // them apart. Anchoring one of them must not open a back door around the guard.
        var kept = NearDuplicateCollapser.Collapse(new[]
        {
            Candidate("pacing", 2, "הקצב איטי מדי.", null),
            Candidate("pacing", 2, "הקצב מהיר מדי.", 3),
        });

        Assert.Equal(2, kept.Count);
    }

    [Fact]
    public void Collapse_TheAnchoredCopySurvives_EvenWhenTheNoAnchorCopyWouldWinTheSurvivorRule()
    {
        // The survivor rule is severity-first, then most-specific, and the NO-ANCHOR copy wins on BOTH: severity 3
        // (the anchored copy is 1) and the longer phrasing. It still must not survive: that would cost the user
        // the chapter link. Anchoredness is a CONSTRAINT here, not a tie-break.
        var noAnchor = Candidate("theme", 3,
            "השילוב בין המדע הגיאולוגי לבין הזיכרון האישי יוצר עומק פואטי ומשמעותי המעניק לספר את ייחודו.", null);
        var anchored = Candidate("theme", 1,
            "השילוב בין המדע (תדרים) לבין הזיכרון האישי יוצר עומק פואטי ומשמעותי.", 2);

        var kept = NearDuplicateCollapser.Collapse(new[] { noAnchor, anchored });

        var survivor = Assert.Single(kept);
        Assert.Same(anchored.Finding, survivor);

        // ...but the survivor takes the MAX severity of the folded pair: an arbitrary anchor must not silently
        // DOWNGRADE a major finding, and the user triages on severity. It is a scalar, not prose, and not a
        // dedup-key input, so lifting it fabricates no text and moves no key.
        Assert.Equal(3, survivor.Severity);
    }

    [Fact]
    public void Collapse_TheFoldIsIndependentOfTheOrderTheWindowsEmittedTheCopiesIn()
    {
        // The windowed engine unions several passes, so input order carries no meaning. Max-severity is
        // commutative and anchored targets are never absorbed, so the fold is order-independent by construction.
        static List<NearDuplicateCollapser.Candidate> Pairs()
        {
            var list = new List<NearDuplicateCollapser.Candidate>();
            foreach (var (dimension, noAnchor, anchored, order) in RealCrossBucketPairs)
            {
                list.Add(Candidate(dimension, 3, noAnchor, null)); // the book-wide copy is the HIGHER severity
                list.Add(Candidate(dimension, 1, anchored, order));
            }
            return list;
        }

        var forward = NearDuplicateCollapser.Collapse(Pairs());
        var reversed = NearDuplicateCollapser.Collapse(Enumerable.Reverse(Pairs()).ToList());

        Assert.Equal(
            Rationales(forward).OrderBy(r => r, StringComparer.Ordinal),
            Rationales(reversed).OrderBy(r => r, StringComparer.Ordinal));
        Assert.All(forward, f => Assert.Equal(3, f.Severity));  // every survivor took the max severity
        Assert.All(reversed, f => Assert.Equal(3, f.Severity));
    }

    [Fact]
    public void Collapse_ByteIdenticalRationaleInDifferentDimensions_CollapsesToOne_UnderTheNearIdentityRule()
    {
        // A BYTE-IDENTICAL sentence filed under two dimensions scores 1.000: one finding the model filed twice, so
        // it renders once. The dimension still separates everything BELOW near-identity, which the 0.818 fence
        // test above pins; only near-identity crosses.
        var kept = NearDuplicateCollapser.Collapse(new[]
        {
            Candidate("tone", 2, ToneA, 0),
            Candidate("theme", 2, ToneA, 0),
        });

        var survivor = Assert.Single(kept);

        // The survivor keeps its OWN dimension label, verbatim. No merged label is fabricated and neither copy is
        // relabelled into the other's dimension: Dimension is a DEDUP-KEY input, so rewriting it would move the
        // key and orphan the user's Status on rebuild.
        Assert.Contains(survivor.Dimension, new[] { "tone", "theme" });
        Assert.Equal(ToneA, survivor.Rationale);

        // Here the two copies are indistinguishable on every axis that matters (both anchored to chapter 0, same
        // severity, same tokens), so the winner falls to the ordinal-smallest dedup key: arbitrary but STABLE, so
        // an identical build always yields the identical survivor, whichever order the windows emitted them in.
        var reversed = NearDuplicateCollapser.Collapse(new[]
        {
            Candidate("theme", 2, ToneA, 0),
            Candidate("tone", 2, ToneA, 0),
        });
        Assert.Equal(survivor.Dimension, Assert.Single(reversed).Dimension);
    }

    // The cross-dimension near-identity fold: one sentence filed under TWO dimensions, which passes 1 and 2
    // never compare. The real A63A6E02 pair below (a character copy anchored to chapter 2, a book-wide
    // continuity copy minus "בפרק Ktiv") scores 1.000: the shorter copy's tokens are a strict SUBSET. The
    // DISTINCT 0.818 pair (fence test above) is why this pass runs at 0.90, not the within-dimension 0.45.

    private const string CrossDimCharacterAnchored =
        "המעבר לדמות הסופר בפרק Ktiv יוצר שינוי חד בטון ובמצב הנפשי של הגיבור, מה שעלול ליצור תחושת ניתוק.";
    private const string CrossDimContinuityNoAnchor =
        "המעבר לדמות הסופר יוצר שינוי חד בטון ובמצב הנפשי של הגיבור, מה שעלול ליצור תחושת ניתוק.";

    // The 0.818 DISTINCT pair. The continuity half is the same real row as ByteIdenticalContinuity above, in two
    // roles: the cross-bucket fold's duplicate and the cross-dimension pass's precision fence.
    private const string RealDistinctContinuity = ByteIdenticalContinuity;
    private const string RealDistinctPlot = "המעבר בין עולם נווה-חול לעולם הנמל בפרקים המאוחרים יוצר תחושת ניתוק פיזי.";

    [Fact]
    public void Similarity_TheCrossDimensionMargin_RealDuplicateAboveTheThreshold_RealDistinctPairBelowIt()
    {
        // The tuning evidence on real rows through the production metric. A normalization change that moves
        // either number fails HERE; the collapse tests below would keep passing after the margin had gone.
        var realDuplicate = NearDuplicateCollapser.Similarity(
            NearDuplicateCollapser.ContentTokens(CrossDimCharacterAnchored),
            NearDuplicateCollapser.ContentTokens(CrossDimContinuityNoAnchor));
        var realDistinctPair = NearDuplicateCollapser.Similarity(
            NearDuplicateCollapser.ContentTokens(RealDistinctContinuity),
            NearDuplicateCollapser.ContentTokens(RealDistinctPlot));

        Assert.Equal(1.000, realDuplicate, 3);      // strict subset → containment 1.0
        Assert.Equal(0.818, realDistinctPair, 3);

        Assert.True(realDuplicate >= NearDuplicateCollapser.CrossDimensionThreshold,
            $"the real cross-dimension DUPLICATE scored {realDuplicate:0.000}, below the {NearDuplicateCollapser.CrossDimensionThreshold} cut-off");
        Assert.True(realDistinctPair < NearDuplicateCollapser.CrossDimensionThreshold,
            $"the real DISTINCT pair scored {realDistinctPair:0.000}, at/above the {NearDuplicateCollapser.CrossDimensionThreshold} cut-off — a real finding would be DELETED");

        // The safe window is (0.818, 1.000]; 0.90 sits near its middle. The margins (0.100 of recall headroom,
        // 0.082 of precision headroom) are thinner than the within-dimension 0.177, which is why the cut-off is
        // near-identity. A floor under both sides makes a change that merely squeaks past the assertions fail.
        Assert.True(realDuplicate - NearDuplicateCollapser.CrossDimensionThreshold >= 0.05,
            $"recall margin collapsed to {realDuplicate - NearDuplicateCollapser.CrossDimensionThreshold:0.000}");
        Assert.True(NearDuplicateCollapser.CrossDimensionThreshold - realDistinctPair >= 0.05,
            $"precision margin collapsed to {NearDuplicateCollapser.CrossDimensionThreshold - realDistinctPair:0.000}");

        // And the two thresholds must stay far apart: the within-dimension 0.45 used across dimensions would merge
        // the 0.818 pair and silently delete a real finding.
        Assert.True(NearDuplicateCollapser.CrossDimensionThreshold > NearDuplicateCollapser.DefaultThreshold + 0.3);
    }

    [Fact]
    public void Collapse_TheRealCrossDimensionPairFromBookA63A6E02_CollapsesToOneAnchoredRow()
    {
        // Two cards, one sentence, at the same severity, so nothing but the anchoredness rule decides the survivor.
        var characterAnchored = Candidate("character", 2, CrossDimCharacterAnchored, 2); // card 3
        var continuityNoAnchor = Candidate("continuity", 2, CrossDimContinuityNoAnchor, null); // card 5

        // PREMISE: different dimension AND different order, so the two keys differ, and passes 1 and 2 never
        // compare across dimensions; only the cross-dimension pass can catch this.
        Assert.NotEqual(characterAnchored.Finding.DedupKey, continuityNoAnchor.Finding.DedupKey);

        var kept = NearDuplicateCollapser.Collapse(new[] { characterAnchored, continuityNoAnchor });

        var survivor = Assert.Single(kept);

        // THE ANCHORED COPY SURVIVES, across dimensions as within one: the user keeps the chapter-2 link, which a
        // book-wide copy cannot give them...
        Assert.Same(characterAnchored.Finding, survivor);
        // ...and keeps its OWN dimension label, verbatim. Nothing is relabelled and no merged label is invented:
        // dropping "continuity" costs nothing the surviving sentence does not already say.
        Assert.Equal("character", survivor.Dimension);
        Assert.Equal(CrossDimCharacterAnchored, survivor.Rationale);
    }

    [Fact]
    public void Collapse_CrossDimension_TheSurvivorTakesTheMaxSeverityOfThePair()
    {
        // The anchored copy wins regardless of severity, so keeping its severity would let an arbitrary anchor
        // silently DOWNGRADE a major finding to a minor one. Severity is a scalar the user triages on, not prose:
        // lifting it fabricates no text (no rationale, action or evidence is merged across copies) and moves no key.
        var characterAnchored = Candidate("character", 1, CrossDimCharacterAnchored, 2);
        var continuityNoAnchor = Candidate("continuity", 3, CrossDimContinuityNoAnchor, null);

        var survivor = Assert.Single(NearDuplicateCollapser.Collapse(new[] { characterAnchored, continuityNoAnchor }));

        Assert.Same(characterAnchored.Finding, survivor);
        Assert.Equal(3, survivor.Severity);
        Assert.Equal(CrossDimCharacterAnchored, survivor.Rationale); // prose untouched: only the scalar moved
    }

    [Fact]
    public void Collapse_CrossDimension_TwoCopiesAnchoredToDifferentRealChapters_NeverMerge_EvenWhenByteIdentical()
    {
        // The different-real-chapters fence holds across dimensions too. Identical prose about chapter 3 and about
        // chapter 9 is TWO findings whatever the model filed them under, and a false merge silently deletes one,
        // which is worse than the visible duplicate it would cure.
        var themeChapterThree = Candidate("theme", 2, ByteIdenticalTheme, 3);
        var plotChapterNine = Candidate("plot", 3, ByteIdenticalTheme, 9);

        var kept = NearDuplicateCollapser.Collapse(new[] { themeChapterThree, plotChapterNine });

        Assert.Equal(2, kept.Count);
        Assert.Contains(kept, f => ReferenceEquals(f, themeChapterThree.Finding));
        Assert.Contains(kept, f => ReferenceEquals(f, plotChapterNine.Finding));
    }

    [Fact]
    public void Collapse_CrossDimension_ABookWideCopyDoesNotLicenceMergingTwoAnchoredCopies()
    {
        // The transitivity trap: A (theme, ch3) and B (plot, ch9) may not merge, but a book-wide copy in a THIRD
        // dimension near-duplicates BOTH. It folds into exactly ONE (the better survivor-order target) and must
        // not bridge A with B, so both real findings survive.
        var themeChapterThree = Candidate("theme", 2, ByteIdenticalTheme, 3);
        var plotChapterNine = Candidate("plot", 3, ByteIdenticalTheme, 9);
        var bookWide = Candidate("continuity", 1, ByteIdenticalTheme, null);

        var kept = NearDuplicateCollapser.Collapse(new[] { bookWide, themeChapterThree, plotChapterNine });

        Assert.Equal(2, kept.Count);
        Assert.Contains(kept, f => ReferenceEquals(f, themeChapterThree.Finding));
        Assert.Contains(kept, f => ReferenceEquals(f, plotChapterNine.Finding));
        Assert.DoesNotContain(kept, f => ReferenceEquals(f, bookWide.Finding));
    }

    [Fact]
    public void Collapse_CrossDimension_ObeysTheShortRationaleGuard()
    {
        // MinContentTokens applies across DIMENSIONS exactly as it does within one. These two say OPPOSITE things
        // and share 2 of 3 content tokens; filing them under different dimensions must not open a back door around
        // the guard any more than anchoring one of them does.
        var kept = NearDuplicateCollapser.Collapse(new[]
        {
            Candidate("pacing", 2, "הקצב איטי מדי.", null),
            Candidate("tone", 2, "הקצב מהיר מדי.", 3),
        });

        Assert.Equal(2, kept.Count);
    }

    [Fact]
    public void Collapse_CrossDimensionPass_DoesNotChangeAnyWithinDimensionOutcome()
    {
        // The same 0.600 means "one finding" inside a dimension and "two" across dimensions: shared vocabulary
        // across dimensions is WEAK evidence (see the 0.818 fence pair). The cross-dimension pass has its own
        // higher cut-off and compares only differing dimensions, so it leaves the within-dimension bar alone.
        var withinDimension = NearDuplicateCollapser.Collapse(new[]
        {
            Candidate("tone", 2, ToneA, 0),
            Candidate("tone", 1, ToneC, 0), // scores 0.600 against ToneA: above 0.45, below 0.90
        });
        Assert.Single(withinDimension);

        var acrossDimensions = NearDuplicateCollapser.Collapse(new[]
        {
            Candidate("tone", 2, ToneA, 0),
            Candidate("theme", 1, ToneC, 0), // the SAME 0.600, now across dimensions
        });
        Assert.Equal(2, acrossDimensions.Count); // the cross-dimension pass does not reach down to 0.45

        // ...and the whole 20-row gold set still collapses to exactly its 10 real findings.
        Assert.Equal(10, NearDuplicateCollapser.Collapse(GoldSet()).Count);
    }

    [Fact]
    public void Collapse_CrossDimensionFold_IsIndependentOfTheOrderTheWindowsEmittedTheCopiesIn()
    {
        // The windowed engine unions several passes, so input order carries no meaning. The pass walks a TOTAL
        // order derived from the data (anchoredness, severity, specificity, key), never from the input sequence.
        var pairs = new List<NearDuplicateCollapser.Candidate>
        {
            Candidate("character", 2, CrossDimCharacterAnchored, 2),
            Candidate("continuity", 3, CrossDimContinuityNoAnchor, null),
            Candidate("continuity", 2, RealDistinctContinuity, null), // the 0.818 fence pair rides along:
            Candidate("plot", 2, RealDistinctPlot, 12),               // it must survive in BOTH orders
        };

        var forward = NearDuplicateCollapser.Collapse(pairs);
        var reversed = NearDuplicateCollapser.Collapse(Enumerable.Reverse(pairs).ToList());

        Assert.Equal(3, forward.Count);
        Assert.Equal(
            forward.Select(f => f.Dimension + "|" + f.Rationale).OrderBy(s => s, StringComparer.Ordinal),
            reversed.Select(f => f.Dimension + "|" + f.Rationale).OrderBy(s => s, StringComparer.Ordinal));

        // The anchored character copy survived (with the max severity), the book-wide continuity copy of it did
        // not, and the DISTINCT continuity/plot pair is untouched, in both directions.
        foreach (var kept in new[] { forward, reversed })
        {
            Assert.Contains(kept, f => f.Rationale == CrossDimCharacterAnchored && f.Dimension == "character" && f.Severity == 3);
            Assert.DoesNotContain(kept, f => f.Rationale == CrossDimContinuityNoAnchor);
            Assert.Contains(kept, f => f.Rationale == RealDistinctContinuity);
            Assert.Contains(kept, f => f.Rationale == RealDistinctPlot);
        }
    }

    // The persisted tier's stricter bar for claiming a user-acted row: a wrong claim on a DISMISSED row means
    // the fresh finding is NOT INSERTED. MayFold cannot help (a book-wide ComparisonOrder is a null WILDCARD),
    // so the threshold is the only guard: 0.60 for a user-acted row claimed across an anchor MISMATCH, else 0.45.

    /// <summary>A real severity-3 factual contradiction from book A63A6E02. With <c>Sev1DanielPraise</c> it
    /// binds the precision side of the user-acted bar.</summary>
    private const string Sev3Contradiction =
        "קיימת סתירה עובדתית בין מצב הדמויות בפרקי המעקב (12-15) לבין פרקי העלילה המרכזיים; דמות 'דניאל' אינה מוזכרת בשום מקום אחר בספר, ואין קשר ברור בינה לבין תמר או אדם.";

    /// <summary>A real, distinct severity-1 praise from the same book and dimension. It scores 0.462 against the
    /// contradiction: two findings of OPPOSITE polarity that a bag-of-words cannot separate.</summary>
    private const string Sev1DanielPraise = "המשך מצב חוסר השינה של דניאל מפרק 14 ל-15 יוצר רצף פיזי ורגשי ברור.";

    [Fact]
    public void UserActedBar_TheTuningEvidence_TheDistinctPairIsBELOWIt_AndEveryRealRewordingIsABOVEIt()
    {
        // THE PRECISION SIDE, the reason the number exists: had the praise been DISMISSED and left BOOK-WIDE (a
        // MayFold wildcard), at the ordinary 0.45 bar the CONTRADICTION would claim that row, never be inserted,
        // and vanish.
        var distinctPair = NearDuplicateCollapser.Similarity(
            NearDuplicateCollapser.ContentTokens(Sev3Contradiction),
            NearDuplicateCollapser.ContentTokens(Sev1DanielPraise));
        Assert.Equal(0.462, distinctPair, 3);
        Assert.True(distinctPair >= NearDuplicateCollapser.DefaultThreshold,
            "premise: the ORDINARY bar does not stop this — that is the bug");
        Assert.True(distinctPair < NearDuplicateCollapser.UserActedAnchorMismatchThreshold,
            $"a real DISTINCT pair scored {distinctPair:0.000}, at/above the {NearDuplicateCollapser.UserActedAnchorMismatchThreshold} " +
            "user-acted bar — the most valuable finding in the corpus would be silently deleted");

        // THE RECALL SIDE: a dismissed finding must not come back when the model rephrases it. The real
        // anchor-MISMATCHED re-wordings are the seven cross-bucket pairs of book A63A6E02, each a book-wide copy
        // beside an anchored copy of the same finding, and all of them must still clear the bar.
        var worstRecall = 1.0;
        foreach (var (_, noAnchor, anchored, _) in RealCrossBucketPairs)
        {
            var sim = NearDuplicateCollapser.Similarity(
                NearDuplicateCollapser.ContentTokens(noAnchor),
                NearDuplicateCollapser.ContentTokens(anchored));
            Assert.True(sim >= NearDuplicateCollapser.UserActedAnchorMismatchThreshold,
                $"a REAL re-wording scored {sim:0.000}, under the {NearDuplicateCollapser.UserActedAnchorMismatchThreshold} bar — " +
                "a dismissed finding would come back as an open card every time the model rephrased it");
            worstRecall = Math.Min(worstRecall, sim);
        }
        Assert.Equal(0.750, worstRecall, 3); // the LOWEST of the seven

        // The safe window is (0.462, 0.750] and 0.60 sits at its midpoint (0.606). A floor under BOTH margins makes
        // a change that merely squeaks past the assertions above still fail.
        Assert.True(NearDuplicateCollapser.UserActedAnchorMismatchThreshold - distinctPair >= 0.10,
            $"precision margin collapsed to {NearDuplicateCollapser.UserActedAnchorMismatchThreshold - distinctPair:0.000}");
        Assert.True(worstRecall - NearDuplicateCollapser.UserActedAnchorMismatchThreshold >= 0.10,
            $"recall margin collapsed to {worstRecall - NearDuplicateCollapser.UserActedAnchorMismatchThreshold:0.000}");

        // ...and the ORDINARY bar keeps its own window from the gold set above: the closest true re-wording is
        // 0.600 and the closest DISTINCT same-dimension pair is 0.273.
        Assert.True(NearDuplicateCollapser.UserActedAnchorMismatchThreshold > NearDuplicateCollapser.DefaultThreshold);
    }

    [Fact]
    public void RequiredPersistedThreshold_IsStricterOnlyWhereAWrongClaimCanMakeAFindingINVISIBLE()
    {
        const double ordinary = NearDuplicateCollapser.DefaultThreshold;                  // 0.45
        const double strict = NearDuplicateCollapser.UserActedAnchorMismatchThreshold;    // 0.60

        // THE ANCHOR MISMATCH (exactly one side book-wide): MayFold's WILDCARD, where the anchors say nothing. On a
        // row the user ACTED on, a claim here suppresses the fresh finding, so the bar is stricter.
        Assert.Equal(strict, NearDuplicateCollapser.RequiredPersistedThreshold(12, null, "dismissed"));
        Assert.Equal(strict, NearDuplicateCollapser.RequiredPersistedThreshold(null, 12, "dismissed"));

        // DONE and ACKNOWLEDGED get the SAME bar as DISMISSED: each is a row the user acted on, and a fresh
        // finding that claims one is not inserted and inherits a "finished" status. One "user acted on this row"
        // predicate keeps a FE or API rename from quietly moving a row out of the fence.
        Assert.Equal(strict, NearDuplicateCollapser.RequiredPersistedThreshold(12, null, "done"));
        Assert.Equal(strict, NearDuplicateCollapser.RequiredPersistedThreshold(12, null, "acknowledged"));

        // ...and an UNKNOWN future status is treated as user-acted too. Fail-CLOSED: a new status must not be able to
        // opt itself out of a fence that guards against silently deleting the user's findings.
        Assert.Equal(strict, NearDuplicateCollapser.RequiredPersistedThreshold(12, null, "snoozed"));
        Assert.Equal(strict, NearDuplicateCollapser.RequiredPersistedThreshold(12, null, null));

        // AN OPEN ROW KEEPS 0.45, IN BOTH ANCHOR REGIMES. Claiming an open row is not a suppression: the row is
        // refreshed and the user still sees one card. Refusing would delete it as vanished and insert the fresh
        // copy: one card either way, so no recall is paid for a stricter bar.
        Assert.Equal(ordinary, NearDuplicateCollapser.RequiredPersistedThreshold(12, null, "open"));
        Assert.Equal(ordinary, NearDuplicateCollapser.RequiredPersistedThreshold(null, 12, "OPEN")); // case-insensitive
        Assert.Equal(ordinary, NearDuplicateCollapser.RequiredPersistedThreshold(12, 12, "open"));

        // A USER-ACTED ROW WHOSE ANCHORS AGREE ALSO KEEPS 0.45: the same real chapter, or both book-wide. That is
        // pass 1's bucket (one dimension, one chapter scope) with agreeing anchor evidence, so it keeps the gold
        // set's margins. Raising it would resurrect dismissed findings for no gain.
        Assert.Equal(ordinary, NearDuplicateCollapser.RequiredPersistedThreshold(12, 12, "dismissed"));
        Assert.Equal(ordinary, NearDuplicateCollapser.RequiredPersistedThreshold(null, null, "dismissed"));
        Assert.Equal(ordinary, NearDuplicateCollapser.RequiredPersistedThreshold(0, 0, "acknowledged")); // ch0 is REAL
    }

    [Fact]
    public void FindPersistedNearDuplicate_ADistinctFinding_CannotClaimABookWideDISMISSEDRow_ButAnOpenOneYes()
    {
        // The same 0.462 pair, at the unit seam, in BOTH row states, so the difference is provably the STATUS and
        // nothing else. Book-wide row (ComparisonOrder null = the MayFold wildcard) vs an anchored fresh finding.
        var fresh = new BookFinding
        {
            Dimension = "continuity", Severity = 3, Rationale = Sev3Contradiction, Verdict = "improve", Status = "open",
            DedupKey = BookFinding.ComputeDedupKey("continuity", 12, Sev3Contradiction),
        };

        static NearDuplicateCollapser.PersistedCandidate Row(string status) =>
            NearDuplicateCollapser.Prepare(
                new BookFinding
                {
                    Id = Guid.NewGuid(), Dimension = "continuity", Severity = 1, Rationale = Sev1DanielPraise,
                    Verdict = "keep", Status = status,
                    DedupKey = BookFinding.ComputeDedupKey("continuity", null, Sev1DanielPraise),
                },
                comparisonOrder: null); // BOOK-WIDE → the wildcard

        var dismissed = Row("dismissed");
        Assert.Null(NearDuplicateCollapser.FindPersistedNearDuplicate(
            fresh, freshOrder: 12, new[] { dismissed }, new HashSet<Guid>(), out _, out _));

        // ...while an OPEN row with the IDENTICAL text and the IDENTICAL anchors IS still claimed at 0.45.
        var open = Row("open");
        var match = NearDuplicateCollapser.FindPersistedNearDuplicate(
            fresh, freshOrder: 12, new[] { open }, new HashSet<Guid>(), out var similarity, out var required);
        Assert.NotNull(match);
        Assert.Same(open.Row, match!.Value.Row);
        Assert.True(similarity > 0);
        Assert.Equal(NearDuplicateCollapser.DefaultThreshold, required); // open row -> the ordinary bar, not the user-acted 0.60
    }

    [Fact]
    public void FindPersistedNearDuplicate_AnUNLABELLEDRow_IsNotFiledUnderPlot_SoItCannotSUPPRESSAPlotFinding()
    {
        // NormalizeDimension falls back to "plot" for a blank dimension; BucketDimension deliberately only
        // case-folds, because the "plot" fallback would let a real plot finding claim an unlabelled DISMISSED
        // row and vanish. Not guessing is fail-open: the fresh copy shows as its own card.
        var freshPlot = new BookFinding
        {
            Dimension = "plot", Severity = 3, Rationale = Sev3Contradiction, Verdict = "improve", Status = "open",
            DedupKey = BookFinding.ComputeDedupKey("plot", 12, Sev3Contradiction),
        };

        // A row a FOREIGN/legacy writer left with a blank dimension. Its prose is IDENTICAL to the fresh finding's,
        // so similarity is not what keeps them apart: only the bucket key is.
        static NearDuplicateCollapser.PersistedCandidate Row(string dimension) =>
            NearDuplicateCollapser.Prepare(
                new BookFinding
                {
                    Id = Guid.NewGuid(), Dimension = dimension, Severity = 3, Rationale = Sev3Contradiction,
                    Verdict = "improve", Status = "dismissed",
                    DedupKey = BookFinding.ComputeDedupKey(dimension, 12, Sev3Contradiction),
                },
                comparisonOrder: 12); // anchors AGREE with the fresh finding → the ordinary 0.45 bar, not the user-acted 0.60

        // PREMISE: the two are the same prose, so they clear the bar with room to spare. If the bucket keys
        // matched, this row WOULD be claimed, which is what the control below proves.
        var blank = Row("");
        Assert.True(
            NearDuplicateCollapser.Similarity(
                NearDuplicateCollapser.ContentTokens(Sev3Contradiction),
                NearDuplicateCollapser.ContentTokens(Sev3Contradiction))
            >= NearDuplicateCollapser.DefaultThreshold,
            "premise: identical prose clears the ordinary threshold");

        // THE FENCE: the blank-dimension row is NOT claimed. The fresh plot finding will be inserted as its own open
        // card. Under the "plot" fallback it would claim this DISMISSED row instead and vanish.
        Assert.Null(NearDuplicateCollapser.FindPersistedNearDuplicate(
            freshPlot, freshOrder: 12, new[] { blank }, new HashSet<Guid>(), out _, out _));

        // THE CONTROL: the identical row, labelled "plot", IS claimed, so the assertion above cannot pass for an
        // unrelated reason (a threshold, MayFold, MinContentTokens). The only difference is the bucket key.
        var labelled = Row("plot");
        var match = NearDuplicateCollapser.FindPersistedNearDuplicate(
            freshPlot, freshOrder: 12, new[] { labelled }, new HashSet<Guid>(), out _, out _);
        Assert.NotNull(match);
        Assert.Same(labelled.Row, match!.Value.Row);
    }

    [Fact]
    public void Collapse_SurvivorIsTheHighestSeverityVariant_NotTheFirstOccurrence()
    {
        // The gold set's fear-as-a-force finding was emitted at severity 1 FIRST and severity 3 second. The
        // exact-key dedup's rule is first-occurrence-wins; this pass deliberately does NOT inherit it, because
        // keeping the severity-1 phrasing would silently DOWNGRADE a major finding to a minor one.
        var kept = NearDuplicateCollapser.Collapse(new[]
        {
            Candidate("theme", 1, FearSev1, 0), // first in
            Candidate("theme", 3, FearSev3, 0),
        });

        Assert.Single(kept);
        Assert.Equal(FearSev3, kept[0].Rationale);
        Assert.Equal(3, kept[0].Severity);
    }

    [Fact]
    public void Collapse_OnEqualSeverity_SurvivorIsTheMostSpecificVariant()
    {
        // Both Morgan rows are severity 1; the longer one is a strict superset of the shorter, so it is kept even
        // when the shorter one is supplied first.
        var kept = NearDuplicateCollapser.Collapse(new[]
        {
            Candidate("character", 1, MorganShort, 0), // first in, and it is NOT the survivor
            Candidate("character", 1, MorganLong, 0),
        });

        Assert.Single(kept);
        Assert.Equal(MorganLong, kept[0].Rationale);
    }

    [Fact]
    public void Collapse_IsIndependentOfTheOrderTheModelEmittedTheVariantsIn()
    {
        // The windowed engine unions several passes, so input order carries no meaning. Reversing it must not
        // change WHICH finding the user is left with.
        var forward = Rationales(NearDuplicateCollapser.Collapse(GoldSet()));
        var reversed = Rationales(NearDuplicateCollapser.Collapse(Enumerable.Reverse(GoldSet()).ToList()));

        Assert.Equal(forward.OrderBy(r => r, StringComparer.Ordinal), reversed.OrderBy(r => r, StringComparer.Ordinal));
    }

    [Fact]
    public void Collapse_VeryShortRationales_AreNeverFuzzyMerged_EvenWhenTheyLookSimilar()
    {
        // "the pacing is too slow" vs "the pacing is too fast": 2 of 3 content tokens shared (Jaccard 0.5,
        // containment 0.67), so ANY useful threshold would merge two findings that say OPPOSITE things. The
        // MinContentTokens floor makes the pass inert exactly where the token metric stops being trustworthy.
        var kept = NearDuplicateCollapser.Collapse(new[]
        {
            Candidate("pacing", 2, "הקצב איטי מדי.", 0),
            Candidate("pacing", 2, "הקצב מהיר מדי.", 0),
        });

        Assert.Equal(2, kept.Count);

        // The guard is one-sided in neither direction: a short rationale cannot be swallowed by a long one either.
        var mixed = NearDuplicateCollapser.Collapse(new[]
        {
            Candidate("tone", 2, ToneA, 0),
            Candidate("tone", 1, "המעבר חד.", 0),
        });
        Assert.Equal(2, mixed.Count);
    }

    [Fact]
    public void Collapse_EmptyOrNullInput_ReturnsEmpty_AndNeverThrows()
    {
        Assert.Empty(NearDuplicateCollapser.Collapse(Array.Empty<NearDuplicateCollapser.Candidate>()));
        Assert.Empty(NearDuplicateCollapser.Collapse(null!));
    }

    [Fact]
    public void ContentTokens_StemmingIsConfluent_SoTheSameWordUnderDifferentParticlesIsTheSameToken()
    {
        // "והמחיר" (and-the-price), "המחיר" (the-price) and "מחיר" (price) are ONE content word; "הדמות"
        // (the-character) and "דמותו" (his-character) share a stem. Stemming must run to a FIXED POINT: capped at
        // two strips, "והמחיר" stems to "מחיר" but "המחיר" to "חיר", and the rewording slips through.
        Assert.Equal(
            NearDuplicateCollapser.ContentTokens("והמחיר"),
            NearDuplicateCollapser.ContentTokens("המחיר"));
        Assert.Equal(
            NearDuplicateCollapser.ContentTokens("המחיר"),
            NearDuplicateCollapser.ContentTokens("מחיר"));

        var a = NearDuplicateCollapser.ContentTokens("והמחיר הדמות");
        var b = NearDuplicateCollapser.ContentTokens("המחיר דמותו");
        Assert.Equal(a.OrderBy(t => t, StringComparer.Ordinal), b.OrderBy(t => t, StringComparer.Ordinal));

        // Stopwords carry no signal and are dropped, so they cannot pad the overlap.
        Assert.Empty(NearDuplicateCollapser.ContentTokens("של את על עם"));
        Assert.Empty(NearDuplicateCollapser.ContentTokens("   "));
        Assert.Empty(NearDuplicateCollapser.ContentTokens(null));
    }

    [Fact]
    public void ContentTokens_StemmingIsConfluent_EvenPastFourStackedProclitics()
    {
        // "וכשהמחיר" (and-when-the-price: four proclitic characters on the root of the test above) must land on
        // the same stem as the bare root. Both reduce to "חיר", because the root itself begins with a proclitic
        // letter (see Stem on symmetric over-stripping): the loop strips until no proclitic is left.
        Assert.Equal(
            NearDuplicateCollapser.ContentTokens("וכשהמחיר"),
            NearDuplicateCollapser.ContentTokens("מחיר"));
    }

    [Fact]
    public void ContentTokens_StemmingIsNotConfluentForA2LetterRoot_TheKnownLimitOfP31()
    {
        // The 3-letter floor behind the two tests above breaks confluence for a 2-letter root: the prefix loop
        // skips a 3-character token ("t.Length >= 4" in Stem), so "בן" (son) and "הבן" (the son) get DIFFERENT
        // stems. A recall loss only: different 2-letter roots still stem apart (below).
        Assert.NotEqual(
            NearDuplicateCollapser.ContentTokens("בן"),
            NearDuplicateCollapser.ContentTokens("הבן"));

        // ...and the 2-letter-root case still cannot make two DIFFERENT short roots collide.
        Assert.NotEqual(
            NearDuplicateCollapser.ContentTokens("בן"),  // son
            NearDuplicateCollapser.ContentTokens("גן"));  // garden
    }

    [Fact]
    public void ContentTokens_AnEmbeddedUnicodeFormatChar_IsStrippedNotSplit_MatchingChapterAnchorResolver()
    {
        // ContentTokens drops Unicode format characters (LRM/RLM/ZWJ/ZWNJ, which Hebrew text picks up from
        // Word/Syncfusion round-trips) as ChapterAnchorResolver.NormalizeTitle does, rather than ending the token
        // on them, so a stray RLM inside a word does not split it in two.
        const char rlm = '‏'; // RIGHT-TO-LEFT MARK
        const char lrm = '‎'; // LEFT-TO-RIGHT MARK

        // A single embedded format char must vanish, exactly as it does for chapter-title matching.
        Assert.Equal(
            NearDuplicateCollapser.ContentTokens("מילה"),
            NearDuplicateCollapser.ContentTokens("מי" + rlm + "לה"));

        // And it must hold for a whole rationale, not just one isolated word: RLM and LRM both.
        Assert.Equal(
            NearDuplicateCollapser.ContentTokens("הקצב איטי מדי בפרק הזה"),
            NearDuplicateCollapser.ContentTokens("הקצב איטי מדי" + rlm + " בפרק" + lrm + " הזה"));
    }

    // The coverage line must fire when nothing collapsed: a guard that reports only its positive count looks the
    // same as one that never ran. Wrapping the log in `if (collapsedTotal > 0)` must turn the first test red.

    [Fact]
    public void Collapse_NothingCollapses_StillLogsOneInformationLine_WithZeroCounts()
    {
        var log = new CapturingLogger();

        // Different dimensions AND different real chapters, so no pass can collapse them: pass 1 buckets by
        // dimension, pass 2 needs a book-wide copy, and pass 3's MayFold refuses two real chapters.
        var kept = NearDuplicateCollapser.Collapse(new[]
        {
            Candidate("plot", 2, PlotA, 0),
            Candidate("continuity", 1, Continuity, 1),
        }, log);

        Assert.Equal(2, kept.Count); // premise: nothing actually collapsed this build

        var entry = Assert.Single(log.Entries);
        Assert.Equal(LogLevel.Information, entry.Level);
        Assert.Contains("near-duplicate collapse", entry.Message, StringComparison.Ordinal);
        Assert.Contains("2 candidate(s) in", entry.Message, StringComparison.Ordinal);
        Assert.Contains("2 survivor(s) out", entry.Message, StringComparison.Ordinal);
        Assert.Contains("collapsed 0", entry.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Collapse_EmptyCandidateSet_NeverReachesTheLogger()
    {
        // The empty-input short-circuit returns before the try block, so there is nothing to log. That does not
        // break the zero-coverage rule: there was no build to report on, unlike the case above.
        var log = new CapturingLogger();
        Assert.Empty(NearDuplicateCollapser.Collapse(Array.Empty<NearDuplicateCollapser.Candidate>(), log));
        Assert.Empty(log.Entries);
    }

    // The one field the passes write is the survivor's Severity. They stage it on an array, the tie-break reads the
    // frozen arrival severities, and the entities are written once, last, after everything that can fault.

    [Fact]
    public void Collapse_AFaultAfterTheFolds_LeavesEVERYSeverityExactlyAsItArrived()
    {
        // On a fault Collapse returns the findings exactly as they arrived: every duplicate, each at its own
        // severity, not at one a fold already lifted. The fault is injected at the logger's coverage line, the
        // last statement before the staged severities are committed, so every pass has run when it faults.
        var candidates = new[]
        {
            Candidate("theme", 1, TanariA, 3),  // the anchored copy: the fold's target
            Candidate("theme", 3, TanariB, null), // the book-wide copy at a HIGHER severity: the lift the fold makes
        };
        Assert.True(
            NearDuplicateCollapser.Similarity(
                NearDuplicateCollapser.ContentTokens(TanariA), NearDuplicateCollapser.ContentTokens(TanariB))
            >= NearDuplicateCollapser.DefaultThreshold,
            "premise: these two really do fold (otherwise there is no severity lift to leave behind)");

        var kept = NearDuplicateCollapser.Collapse(candidates, new ThrowingLogger());

        // FAIL-SAFE: both findings come back, un-collapsed.
        Assert.Equal(2, kept.Count);

        // ...and UNMUTATED: the anchored copy keeps severity 1, though the fold had staged a lift to 3.
        Assert.Equal(1, candidates[0].Finding.Severity);
        Assert.Equal(3, candidates[1].Finding.Severity);
    }

    // The tie-break must not read a value the pass itself mutates. These four rationales are SYNTHETIC: the case
    // needs an exact similarity tie between two anchored targets plus a prior fold onto one of them, which the
    // real corpora do not contain. Each word is one token (none is a stopword, and the Hebrew stemmer leaves ASCII
    // alone), and every premise is asserted through the shipped Similarity/ContentTokens.
    private const string TieAnchoredSix = "narrator pacing sequence dialogue banter wit";           // A1, chapter 1
    private const string TieAnchoredSeven = "rhythm cadence momentum imagery symbol colour texture"; // A2, chapter 2
    private const string TieBookWideTies = "narrator pacing sequence rhythm cadence momentum";       // N: ties A1 vs A2
    private const string TieBookWideLifts = "dialogue banter wit footnote margin";                   // M: folds into A1

    [Fact]
    public void Collapse_AnEarlierFold_DoesNotChangeWhichTargetALaterEquallySimilarCopyFoldsInto()
    {
        // A fold lifts its target's severity, so a tie-break that read the live severity would let an earlier fold
        // change which target a later, equally similar copy chooses. Setup, every premise asserted below:
        //   A1 (ch1, sev 1, 6 tokens)  <- M folds into it by similarity (0.600 vs 0.000) and lifts it to severity 3
        //   A2 (ch2, sev 1, 7 tokens)  <- the tie-break's winner: same arrival severity, more tokens
        //   N  (book-wide, sev 2)      <- exactly as similar to A1 as to A2 (0.500 each), so the tie-break decides
        //   M  (book-wide, sev 3)      <- visited first (its DedupKey sorts lower), unrelated to N (0.000)
        // Reading the arrival severities (1 and 1), the tie-break falls through to the token count and N folds
        // into A2, as it does with M absent: an unrelated fold in the dimension must not move this decision.
        var a1 = Candidate("tone", 1, TieAnchoredSix, 1);
        var a2 = Candidate("tone", 1, TieAnchoredSeven, 2);
        var n = Candidate("tone", 2, TieBookWideTies, null);
        var m = Candidate("tone", 3, TieBookWideLifts, null);

        double Sim(string x, string y) => NearDuplicateCollapser.Similarity(
            NearDuplicateCollapser.ContentTokens(x), NearDuplicateCollapser.ContentTokens(y));

        // PREMISES, through the shipped metric.
        Assert.Equal(Sim(TieBookWideTies, TieAnchoredSix), Sim(TieBookWideTies, TieAnchoredSeven), 10); // N: a real TIE
        Assert.Equal(0.500, Sim(TieBookWideTies, TieAnchoredSix), 3);                                   // ...above 0.45
        Assert.Equal(0.600, Sim(TieBookWideLifts, TieAnchoredSix), 3);                                  // M prefers A1
        Assert.Equal(0.000, Sim(TieBookWideLifts, TieAnchoredSeven), 3);                                // M cannot see A2
        Assert.Equal(0.000, Sim(TieBookWideLifts, TieBookWideTies), 3);   // ...and b4 does not collapse M and N first
        Assert.True(
            string.CompareOrdinal(m.Finding.DedupKey, n.Finding.DedupKey) < 0,
            "premise: M is visited BEFORE N (DedupKey order), so its fold is the one that could poison N's tie-break");
        Assert.True(
            NearDuplicateCollapser.ContentTokens(TieAnchoredSeven).Count
            > NearDuplicateCollapser.ContentTokens(TieAnchoredSix).Count,
            "premise: at EQUAL base severity the tie-break prefers A2 (more content tokens)");

        // CONTROL: with M absent, N folds into A2 (the tie-break's answer on the arrival severities).
        var withoutM = new[] { Candidate("tone", 1, TieAnchoredSix, 1), Candidate("tone", 1, TieAnchoredSeven, 2), Candidate("tone", 2, TieBookWideTies, null) };
        Assert.Equal(2, NearDuplicateCollapser.Collapse(withoutM).Count);
        Assert.Equal(1, withoutM[0].Finding.Severity);          // A1 untouched
        Assert.Equal(2, withoutM[1].Finding.Severity);          // A2 took N's severity → N folded HERE

        // THE TEST: add M, which folds into A1 and lifts it to 3. N's choice must NOT move.
        var candidates = new[] { a1, a2, n, m };
        var kept = NearDuplicateCollapser.Collapse(candidates);

        Assert.Equal(2, kept.Count);                 // both book-wide copies folded away; both anchored copies remain
        Assert.Equal(3, a1.Finding.Severity);        // A1 lifted by M, as before
        Assert.Equal(2, a2.Finding.Severity);        // N still folded into A2, not into the A1 that M lifted
    }

    /// <summary>An ILogger that faults on everything but a warning. <c>Collapse</c> writes its coverage line after
    /// every pass and immediately before it commits the staged severities, so a fault here comes as late as a
    /// fault can and still finds no finding written to.</summary>
    private sealed class ThrowingLogger : ILogger
    {
        public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScopeShim.Instance;
        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.Warning; // let the fail-safe's own log through
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel != LogLevel.Warning)
                throw new InvalidOperationException("logger faulted");
        }

        private sealed class NullScopeShim : IDisposable
        {
            public static readonly NullScopeShim Instance = new();
            public void Dispose() { }
        }
    }

    /// <summary>Minimal capturing ILogger for asserting a log line fired (and at what level), without pulling in
    /// BookReviewServiceTests' private CapturingLoggerProvider.</summary>
    private sealed class CapturingLogger : ILogger
    {
        public readonly List<(LogLevel Level, string Message)> Entries = new();
        public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Entries.Add((logLevel, formatter(state, exception)));

        private sealed class NullScope : IDisposable
        {
            public static readonly NullScope Instance = new();
            public void Dispose() { }
        }
    }
}
