using System;
using System.Collections.Generic;
using System.Linq;
using Pagedraft.Api.Services.Chat;
using Xunit;

namespace Pagedraft.Api.Tests;

/// <summary>
/// The retrieval ranking. A ranking change never fails; it produces a subtly worse answer, so it is
/// pinned here, where <see cref="GuideSelector"/> is pure (no model, clock or filesystem).
///
/// <para>Synthetic documents isolate each rule (weights, the cross-language penalty, the tie-break); the
/// real corpus proves the rules pick the right document for the questions an author asks.</para>
/// </summary>
public class ProductChatSelectorTests
{
    private static GuideDocument Doc(string id, string lang, int prefix, params string[] headings)
        => new(
            Id: id, Stage: id, Audience: "author", Updated: "2026-08-02", Lang: lang,
            FileName: $"{prefix:00}-{id}{(lang == "he" ? ".he" : "")}.md",
            NumericPrefix: prefix, Headings: headings, Body: $"body of {id} ({lang})");

    /// <summary>
    /// Five en/he pairs: at least N of each language, as in the shipped corpus, so the twin tests exercise
    /// ranking. Fewer than N same-language documents would test the filler edge, which has its own test.
    /// </summary>
    private static GuideDocument[] PairedCorpus() => new[]
    {
        Doc("workflow-overview", "en", 0, "How the work flows"),
        Doc("workflow-overview", "he", 0, "איך העבודה מתקדמת"),
        Doc("import", "en", 10, "Importing a manuscript"),
        Doc("import", "he", 10, "ייבוא כתב יד"),
        Doc("chapter-editing-passes", "en", 30, "The chapter editing passes"),
        Doc("chapter-editing-passes", "he", 30, "מעברי העריכה על פרק"),
        Doc("export", "en", 50, "Exporting your book"),
        Doc("export", "he", 50, "ייצוא הספר"),
        Doc("faq", "en", 90, "Questions the work raises"),
        Doc("faq", "he", 90, "שאלות שהעבודה מעלה")
    };

    /// <summary>Headings outrank frontmatter: a document whose HEADING matches beats
    /// one whose id/stage matches, which is why the weights are separate constants.</summary>
    [Fact]
    public void AHeadingMatch_OutranksAFrontmatterMatch()
    {
        var corpus = new[]
        {
            Doc("alpha", "en", 10, "Something else entirely"),   // id/stage match only
            Doc("beta", "en", 20, "How alpha works")             // heading match only
        };

        var selected = GuideSelector.Select("alpha", corpus, "en", count: 2);

        Assert.Equal(2, selected.Count);
        Assert.Equal("beta", selected[0].Id);
        Assert.True(GuideSelector.HeadingWeight > GuideSelector.FrontmatterWeight);
    }

    /// <summary>
    /// A Hebrew question selects the Hebrew guide and no English one, asserted over the whole selection:
    /// the cross-language penalty decides only the top of the ranking, and the language tie-break is what
    /// keeps an English twin out of a filler slot.
    /// </summary>
    [Fact]
    public void AHebrewQuestion_SelectsTheHebrewGuide_AndNeverItsEnglishTwin()
    {
        var selected = GuideSelector.Select("איך עושים ייצוא של הספר?", PairedCorpus(), "he", count: 4);

        Assert.NotEmpty(selected);                                   // the population, before any "none is bad"
        Assert.Equal("export", selected[0].Id);
        Assert.Equal("he", selected[0].Lang);
        Assert.All(selected, d => Assert.Equal("he", d.Lang));
    }

    /// <summary>
    /// The mirror image is deliberately weaker. The frontmatter <c>id</c>/<c>stage</c> slugs are English on
    /// both halves of a pair (<c>50-export.he.md</c> is also <c>id: export</c>), so an English question can
    /// reach the Hebrew twin lexically at the 0.5 penalty and pull it into a filler slot ahead of a
    /// zero-scoring English guide. The penalty is a preference, not an exclusion, so that is not a defect;
    /// what must hold is that the English guide is first and outranks its own twin.
    /// </summary>
    [Fact]
    public void AnEnglishQuestion_RanksTheEnglishGuideFirst_AboveItsHebrewTwin()
    {
        var selected = GuideSelector.Select("how do I export my book", PairedCorpus(), "en", count: 4);

        Assert.NotEmpty(selected);
        Assert.Equal("export", selected[0].Id);
        Assert.Equal("en", selected[0].Lang);

        var english = selected.ToList().FindIndex(d => d.Id == "export" && d.Lang == "en");
        var hebrew = selected.ToList().FindIndex(d => d.Id == "export" && d.Lang == "he");
        Assert.Equal(0, english);
        Assert.True(hebrew < 0 || hebrew > english,
            "the English guide must outrank its Hebrew twin for an English question.");
    }

    /// <summary>
    /// The edge of the twin property: it holds while same-language material fills N, as the shipped corpus
    /// does (7 Hebrew guides against N of 4). When it runs out, the selector still returns its top N, so
    /// the last slots go to cross-language documents, which a partially translated guide set hits first.
    /// </summary>
    [Fact]
    public void WhenSameLanguageMaterialRunsOut_ACrossLanguageGuideFillsTheSlot_RatherThanReturningFewer()
    {
        var corpus = new[]
        {
            Doc("export", "he", 50, "ייצוא הספר"),
            Doc("import", "he", 10, "ייבוא כתב יד"),
            Doc("faq", "en", 90, "Questions the work raises"),
            Doc("guides-index", "en", 99, "PageDraft guides")
        };

        var selected = GuideSelector.Select("איך עושים ייצוא של הספר?", corpus, "he", count: 4);

        Assert.Equal(4, selected.Count);
        Assert.Equal(new[] { "he", "he", "en", "en" }, selected.Select(d => d.Lang).ToArray());
    }

    /// <summary>
    /// The cross-language penalty is a preference, not an exclusion: an English-only document (such as
    /// <c>README.md</c>, which has no Hebrew sibling) still wins a Hebrew question when it is the only
    /// relevant source, so answering in Hebrew from an English source needs no second code path.
    /// </summary>
    [Fact]
    public void ACrossLanguageGuide_StillWins_WhenItIsClearlyTheBestMatch()
    {
        var corpus = new[]
        {
            // English-only, and the only document that says anything about DOCX.
            Doc("guides-index", "en", 99, "DOCX and Syncfusion formats"),
            Doc("faq", "he", 90, "שאלות נפוצות")
        };

        var selected = GuideSelector.Select("מה קורה עם DOCX ועם Syncfusion?", corpus, "he", count: 2);

        Assert.Equal("guides-index", selected[0].Id);
        Assert.Equal("en", selected[0].Lang);
    }

    /// <summary>The penalty's arithmetic, stated as a number so a future weight change is visible.</summary>
    [Fact]
    public void TheCrossLanguagePenalty_HalvesTheScore_AndNothingElse()
    {
        var tokens = GuideSelector.Tokenize("export");
        var doc = Doc("export", "en", 50, "Exporting");

        var same = GuideSelector.Score(tokens, doc, "en");
        var cross = GuideSelector.Score(tokens, doc, "he");

        Assert.True(same > 0, "the fixture must actually match, or the ratio below is 0 == 0.");
        Assert.Equal(same * GuideSelector.CrossLanguagePenalty, cross, precision: 9);
        Assert.Equal(0.5, GuideSelector.CrossLanguagePenalty);
    }

    /// <summary>
    /// The tie-break is deterministic and total: same language first, then numeric prefix, then filename.
    /// The prefix does not order an en/he twin (both halves of <c>50-export</c> are prefix 50), so without
    /// the language step the pair falls through to the filename and interleaves by prefix: a zero-scoring
    /// other-language twin could take a filler slot ahead of a same-language guide with a higher prefix.
    /// </summary>
    [Fact]
    public void EquallyScoredGuides_AreOrderedByLanguageThenNumericPrefixThenFileName()
    {
        var corpus = new[]
        {
            Doc("zeta", "en", 90),
            Doc("zeta", "he", 90),
            Doc("alpha", "en", 10),
            Doc("alpha", "he", 10),
            Doc("mid", "he", 50)
        };

        // A question that matches nothing: every score is 0, so the ORDER is entirely the tie-break.
        var selected = GuideSelector.Select("qqqq", corpus, "he", count: 5);

        Assert.Equal(
            new[] { "10-alpha.he.md", "50-mid.he.md", "90-zeta.he.md", "10-alpha.md", "90-zeta.md" },
            selected.Select(d => d.FileName).ToArray());
    }

    /// <summary>
    /// The selector never decides "no coverage": on a question that matches nothing it still returns its
    /// top N. Judging coverage is the model's job under the grounding rule, and a selector that refused
    /// early would turn a coverage question into a retrieval failure.
    /// </summary>
    [Fact]
    public void AQuestionThatMatchesNothing_StillReturnsN_RatherThanRefusing()
    {
        var corpus = new[] { Doc("a", "he", 10), Doc("b", "he", 20), Doc("c", "he", 30), Doc("d", "he", 40), Doc("e", "he", 50) };

        Assert.Equal(4, GuideSelector.Select("zzzz yyyy", corpus, "he").Count);
    }

    [Fact]
    public void AnEmptyCorpus_SelectsNothing_WithoutThrowing()
        => Assert.Empty(GuideSelector.Select("anything", Array.Empty<GuideDocument>(), "he"));

    [Fact]
    public void ACorpusSmallerThanN_ReturnsAllOfIt()
    {
        var corpus = new[] { Doc("a", "he", 10), Doc("b", "he", 20) };
        Assert.Equal(2, GuideSelector.Select("a", corpus, "he").Count);
    }

    /// <summary>Stop words must not decide a ranking: "how do I get the thing" is a question shape, not
    /// a topic. Pinned because the tokenizer silently dropping the wrong word is invisible otherwise.</summary>
    [Fact]
    public void StopWordsAndSingleCharacters_AreNotTokens()
    {
        var tokens = GuideSelector.Tokenize("How do I get the X for my book?");

        Assert.Contains("book", tokens);
        Assert.DoesNotContain("the", tokens);
        Assert.DoesNotContain("how", tokens);
        Assert.DoesNotContain("my", tokens);
        Assert.DoesNotContain("x", tokens);   // single character
    }

    [Fact]
    public void TokenizationIsCaseFolded_AndSplitsOnPunctuation()
        => Assert.Equal(new[] { "book", "export" }, GuideSelector.Tokenize("Export, BOOK.").OrderBy(t => t, StringComparer.Ordinal).ToArray());

    /// <summary>
    /// The ranking against the guides an author will actually be answered from. Each row states the
    /// question and the guide that must come FIRST; the population is pinned by
    /// <c>LoadRealCorpus</c>, so a corpus that failed to load cannot green this.
    /// </summary>
    [Theory]
    [InlineData("How do I export my book to Word?", "en", "export")]
    [InlineData("How do I import a DOCX manuscript?", "en", "import")]
    [InlineData("What does the whole-book review find?", "en", "whole-book-review")]
    [InlineData("איך מייצאים את הספר?", "he", "export")]
    [InlineData("איך כתב היד מפוצל לפרקים?", "he", "import")]
    public void TheRealCorpus_RanksTheRightGuideFirst(string question, string language, string expectedId)
    {
        var corpus = ProductChatCorpusTests.LoadRealCorpus();

        var selected = GuideSelector.Select(question, corpus.Documents, language);

        Assert.Equal(GuideSelector.DefaultCount, selected.Count);
        Assert.Equal(expectedId, selected[0].Id);
        Assert.Equal(language, selected[0].Lang);
    }

    /// <summary>
    /// The owner's literary-pass question reaches <c>chapter-editing-passes</c> only through the
    /// inflection tolerance: under exact matching none of its three topic tokens hits the guide
    /// (<c>ספרותית</c> against the heading <c>## ספרותי</c>, <c>מריץ</c> against <c>## איך מריצים
    /// מעבר</c>, and <c>עריכה</c> against the H1 <c># מעברי העריכה על פרק</c>).
    /// </summary>
    [Fact]
    public void TheOwnersLiteraryPassQuestion_SelectsTheGuideThatAnswersIt_AndRanksItFirst()
    {
        const string ownersQuestion = "איך אני מריץ עריכה ספרותית?";
        var corpus = ProductChatCorpusTests.LoadRealCorpus();

        Assert.NotEmpty(corpus.Documents);                       // the floor, before any ranking claim
        Assert.Equal(15, corpus.Documents.Count);

        var tokens = GuideSelector.Tokenize(ownersQuestion);
        var answering = Assert.Single(corpus.Documents, d => d.Id == "chapter-editing-passes" && d.Lang == "he");

        // Without the inflection tolerance this score is 0, and the tie-break pushes the guide out of the
        // 4-slot selection.
        Assert.True(GuideSelector.Score(tokens, answering, "he") > 0,
            "the guide that answers the owner's question must score for it, not reach the prompt by tie-break.");

        var selected = GuideSelector.Select(ownersQuestion, corpus.Documents, "he");

        Assert.Equal(GuideSelector.DefaultCount, selected.Count);
        Assert.Equal("chapter-editing-passes", selected[0].Id);
        Assert.Equal("he", selected[0].Lang);
    }

    /// <summary>
    /// Questions that ranked their answering guide first under exact matching must still do so. Loosening a
    /// matcher is the silent-regression class <see cref="GuideSelector"/>'s docstring warns about, so the
    /// proof is a pinned list of rankings that were right, not an argument that they are still plausible.
    /// </summary>
    [Theory]
    // The client's six example chips, as they ship in its chat-strings.ts
    [InlineData("איך מייבאים כתב יד?", "he", "import")]
    [InlineData("מה נדרש כדי להריץ עריכה התפתחותית על הספר?", "he", "whole-book-review")]
    [InlineData("מהם מעברי העריכה על פרק?", "he", "chapter-editing-passes")]
    [InlineData("How do I import a manuscript?", "en", "import")]
    [InlineData("What does the developmental review need first?", "en", "whole-book-review")]
    [InlineData("Which editing passes does a chapter have?", "en", "chapter-editing-passes")]
    // An English twin and a Hebrew rephrasing of the owner's literary-pass question
    [InlineData("How do I run the Literary pass on a chapter?", "en", "chapter-editing-passes")]
    [InlineData("איך מריצים מעבר על פרק?", "he", "chapter-editing-passes")]
    // Hebrew questions the guides cover
    [InlineData("מה צריך להיות מוכן לפני שאפשר להריץ עריכה התפתחותית?", "he", "whole-book-review")]
    [InlineData("אילו סוגי קבצים אפשר לייבא ל-PageDraft?", "he", "import")]
    public void TheAlreadyCorrectRankings_AreUnchangedByTheInflectionTolerance(
        string question, string language, string expectedFirstId)
    {
        var corpus = ProductChatCorpusTests.LoadRealCorpus();
        Assert.NotEmpty(corpus.Documents);

        var selected = GuideSelector.Select(question, corpus.Documents, language);

        Assert.Equal(GuideSelector.DefaultCount, selected.Count);
        Assert.Equal(expectedFirstId, selected[0].Id);
        Assert.Equal(language, selected[0].Lang);
    }

    /// <summary>
    /// A token that is not all Hebrew letters has no inflection keys, so it only ever matches exactly: the
    /// inflection tolerance cannot change how an English question scores, against documents in either
    /// language.
    /// </summary>
    [Theory]
    [InlineData("export")]        // Latin
    [InlineData("pagedraft")]
    [InlineData("docx2")]         // digit
    [InlineData("עריכהa")]        // mixed script - one Latin letter is enough to disqualify it
    public void ATokenThatIsNotAllHebrew_HasNoInflectionKeys(string token)
        => Assert.Empty(GuideSelector.InflectionKeys(token));

    /// <summary>
    /// The same bound on the shipped corpus: two English selections are pinned whole (every id, language
    /// and order), so a loosening that reached Latin tokens fails here instead of showing up as a subtly
    /// worse English answer. <c>import[he]</c> in the first row is the wrong-language twin taking a
    /// slot, pinned as it is.
    /// </summary>
    [Fact]
    public void AnEnglishSelection_IsUnchanged_IncludingTheWrongLanguageTwinF3StillTakesASlot()
    {
        var corpus = ProductChatCorpusTests.LoadRealCorpus();
        Assert.NotEmpty(corpus.Documents);

        Assert.Equal(
            new[] { "import[en]", "faq[en]", "import[he]", "workflow-overview[en]" },
            GuideSelector.Select("How do I import a manuscript?", corpus.Documents, "en")
                .Select(d => $"{d.Id}[{d.Lang}]").ToArray());

        Assert.Equal(
            new[] { "chapter-editing-passes[en]", "faq[en]", "book-setup-and-intelligence[en]", "chapter-editing-passes[he]" },
            GuideSelector.Select("How do I run the Literary pass on a chapter?", corpus.Documents, "en")
                .Select(d => $"{d.Id}[{d.Lang}]").ToArray());
    }

    /// <summary>
    /// The inflection tolerance applies to headings only, never to the frontmatter <c>id</c>/<c>stage</c>.
    /// Those slugs are shared by both halves of an en/he pair, so the tolerance reaching them would open a
    /// new path to a wrong-language twin.
    /// </summary>
    [Fact]
    public void TheInflectionTolerance_NeverReachesTheFrontmatter_OnlyTheHeadings()
    {
        var frontmatterOnly = new GuideDocument(
            Id: "עריכות", Stage: "עריכות", Audience: "author", Updated: "2026-08-06", Lang: "he",
            FileName: "10-x.he.md", NumericPrefix: 10, Headings: new[] { "משהו אחר לגמרי" }, Body: "b");
        var headingOnly = new GuideDocument(
            Id: "other", Stage: "other", Audience: "author", Updated: "2026-08-06", Lang: "he",
            FileName: "20-y.he.md", NumericPrefix: 20, Headings: new[] { "עריכות של פרק" }, Body: "b");

        var tokens = GuideSelector.Tokenize("עריכה");

        // The heading reaches it at the inflected weight...
        Assert.Equal(GuideSelector.InflectedHeadingWeight, GuideSelector.Score(tokens, headingOnly, "he"), precision: 9);
        // ...the identical string in the frontmatter does not reach it at all.
        Assert.Equal(0.0, GuideSelector.Score(tokens, frontmatterOnly, "he"), precision: 9);
    }

    /// <summary>
    /// At least <see cref="GuideSelector.MinInflectionStemLength"/> letters shared, at most
    /// <see cref="GuideSelector.MaxInflectionLettersRemoved"/> removed. The matches are shapes real
    /// questions hit; the non-matches are the collisions a naive short-stem rule would produce, which the
    /// floor exists to prevent.
    /// </summary>
    [Theory]
    // Shapes real questions hit, including the owner's literary-pass question.
    [InlineData("ספרותית", "ספרותי", true)]      // the owner's word against the guide's pass name
    [InlineData("מריץ", "מריצים", true)]          // final-form fold plus a plural suffix
    [InlineData("עריכה", "העריכה", true)]         // the definite article
    [InlineData("עריכה", "עריכת", true)]          // construct state
    [InlineData("מעברי", "מעברים", true)]
    // A token of four letters or fewer is never stripped, so short stems cannot collide.
    [InlineData("הגהה", "הגה", false)]
    [InlineData("שכבה", "כבה", false)]
    [InlineData("הספר", "ספר", false)]
    // This is a single-affix tolerance, not a stemmer: it does not cross binyanim, and it will not
    // strip two prefixes or a prefix and a two-letter suffix together.
    [InlineData("לרוץ", "מריצים", false)]
    [InlineData("ספרותית", "ולספרותי", false)]
    [InlineData("ייצוא", "ייבוא", false)]         // one letter apart in the MIDDLE, never a match
    public void TheInflectionTolerance_MatchesOnlyASharedStemOfAtLeastFourLetters(
        string questionToken, string headingToken, bool shouldMatch)
    {
        var headingStems = GuideSelector.InflectionKeys(headingToken);

        Assert.Equal(shouldMatch, GuideSelector.MatchesByInflection(questionToken, headingStems));
        // ...and symmetrically, since neither side is privileged.
        Assert.Equal(shouldMatch, GuideSelector.MatchesByInflection(headingToken, GuideSelector.InflectionKeys(questionToken)));
    }

    /// <summary>The floor stated as a number, and the fact that it disables stripping entirely for a
    /// short token, which is where the collision risk lives.</summary>
    [Fact]
    public void ATokenAtOrBelowTheStemFloor_HasOnlyItselfAsAKey()
    {
        Assert.Equal(4, GuideSelector.MinInflectionStemLength);
        Assert.Equal(2, GuideSelector.MaxInflectionLettersRemoved);

        Assert.Equal(new[] { "הגהה" }, GuideSelector.InflectionKeys("הגהה").ToArray());
        Assert.Empty(GuideSelector.InflectionKeys("פרק"));    // three letters: below the floor entirely
    }

    /// <summary>
    /// The inflection tolerance is additive and weaker than an exact match: a guide whose heading carries
    /// the author's actual word outranks one carrying only a related form, and a heading carrying both
    /// counts once.
    /// </summary>
    [Fact]
    public void AnExactHeadingMatch_OutranksAnInflectedOne_AndTheyAreNeverBothCounted()
    {
        var exact = Doc("exact", "he", 90, "עריכה של פרק");
        var inflected = Doc("inflected", "he", 10, "העריכה של פרק");

        var selected = GuideSelector.Select("עריכה", new[] { exact, inflected }, "he", count: 2);

        // The inflected document has the LOWER numeric prefix, so if the two scored equally the
        // tie-break would put it first. It does not.
        Assert.Equal("exact", selected[0].Id);
        Assert.True(GuideSelector.HeadingWeight > GuideSelector.InflectedHeadingWeight);
        Assert.True(GuideSelector.InflectedHeadingWeight > GuideSelector.FrontmatterWeight);

        var tokens = GuideSelector.Tokenize("עריכה");
        // A heading carrying BOTH forms is worth one exact match, not an exact plus an inflected one.
        var both = Doc("both", "he", 20, "עריכה של פרק", "העריכה של פרק");
        Assert.Equal(GuideSelector.HeadingWeight, GuideSelector.Score(tokens, both, "he"), precision: 9);
    }

    /// <summary>
    /// Every synonym-table target occurs verbatim as a heading token in the real corpus: a target the
    /// headings do not carry can never fire. This also catches the corpus moving under the table: renaming
    /// <c>## Proofread</c> would silently disable <c>typos -> proofread</c>.
    /// </summary>
    [Fact]
    public void EveryExpansionTarget_OccursVerbatimInAShippedGuideHeading()
    {
        var corpus = ProductChatCorpusTests.LoadRealCorpus();
        Assert.NotEmpty(corpus.Documents);

        var headingTokens = new HashSet<string>(StringComparer.Ordinal);
        foreach (var doc in corpus.Documents)
        foreach (var heading in doc.Headings)
        foreach (var token in GuideSelector.Tokenize(heading))
            headingTokens.Add(token);

        // Proves the corpus loaded, in both scripts, before the sweep names any target as ungrounded.
        Assert.True(headingTokens.Count > 50, $"only {headingTokens.Count} heading tokens: the corpus did not load.");
        Assert.Contains("proofread", headingTokens);
        Assert.Contains("ייבוא", headingTokens);

        var ungrounded = GuideQueryExpansion.Entries
            .SelectMany(entry => entry.Value.Select(target => $"{entry.Key} -> {target}"))
            .Where(pair => !headingTokens.Contains(pair.Split(" -> ")[1]))
            .OrderBy(s => s, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(Array.Empty<string>(), ungrounded);
    }

    /// <summary>
    /// Structural bounds, asserted over the table: every key survives tokenization (a stop word or a single
    /// character is never produced by <see cref="GuideSelector.Tokenize"/>, so it could never fire), and no
    /// entry crosses scripts, which keeps an English question from reaching a Hebrew heading this way.
    /// </summary>
    [Fact]
    public void EveryExpansionEntry_KeepsItsKeyTokenizable_AndNeverCrossesScripts()
    {
        Assert.NotEmpty(GuideQueryExpansion.Entries);

        foreach (var (key, targets) in GuideQueryExpansion.Entries)
        {
            Assert.Equal(new[] { key }, GuideSelector.Tokenize(key).ToArray());
            Assert.NotEmpty(targets);

            var keyIsHebrew = GuideQueryExpansion.IsAllHebrew(key);
            foreach (var target in targets)
            {
                Assert.Equal(new[] { target }, GuideSelector.Tokenize(target).ToArray());
                Assert.True(
                    GuideQueryExpansion.IsAllHebrew(target) == keyIsHebrew,
                    $"'{key} -> {target}' crosses scripts. Query expansion must stay inside one script, or an " +
                    "English question gains a path to a Hebrew heading that F3's measurements never saw.");
            }
        }
    }

    /// <summary>
    /// The floor that bounds the clitic-stripped lookup: every HEBREW key is at least
    /// <see cref="GuideSelector.MinInflectionStemLength"/> letters, so stripping one leading clitic can
    /// only ever land on a curated four-letter-or-longer word. Without this a future two-letter key
    /// would start matching half the language.
    /// </summary>
    [Fact]
    public void EveryHebrewExpansionKey_IsAtLeastTheInflectionStemFloor()
    {
        var hebrewKeys = GuideQueryExpansion.Entries.Keys.Where(GuideQueryExpansion.IsAllHebrew).ToArray();

        Assert.NotEmpty(hebrewKeys);
        Assert.All(hebrewKeys, k => Assert.True(
            k.Length >= GuideSelector.MinInflectionStemLength,
            $"Hebrew expansion key '{k}' is shorter than the {GuideSelector.MinInflectionStemLength}-letter floor."));
    }

    /// <summary>
    /// The lookup itself: as typed, and through at most ONE leading Hebrew clitic. Latin tokens are
    /// never stripped, and a token the table does not carry expands to nothing.
    /// </summary>
    [Theory]
    [InlineData("upload", "import")]
    [InlineData("typos", "proofread")]
    [InlineData("קובץ", "קבצים")]
    [InlineData("הקובץ", "קבצים")]        // one definite article
    [InlineData("בסקירה", "התפתחותית")]   // one preposition
    public void Expand_ReachesTheHeadingTerm_AsTypedAndThroughOneHebrewClitic(string token, string expected)
        => Assert.Contains(expected, GuideQueryExpansion.Expand(token));

    [Theory]
    [InlineData("chapter")]          // an ordinary word the table does not carry
    [InlineData("shortcut")]         // deliberately absent: the corpus has no such topic to route to
    [InlineData("קיצור")]
    [InlineData("ההקובץ")]           // two clitics: only one is ever stripped
    public void Expand_ReturnsNothing_ForATokenTheTableDoesNotCarry(string token)
        => Assert.Empty(GuideQueryExpansion.Expand(token));

    /// <summary>
    /// A paraphrase reaches the guide that answers it through the synonym table. Each row must rank the
    /// wrong guide first under exact and inflected matching alone; a row carrying another token that wins
    /// the ranking on its own passes with or without the table, so it proves nothing here.
    /// </summary>
    [Theory]
    [InlineData("Where do I upload the finished draft?", "en", "import")]
    [InlineData("How do I fix spelling in what I wrote?", "en", "chapter-editing-passes")]
    [InlineData("How do I download the finished book?", "en", "export")]
    [InlineData("איך עושים העלאה של הקובץ?", "he", "import")]
    [InlineData("מה כוללת הסקירה של הספר?", "he", "whole-book-review")]
    [InlineData("איך מתקנים שגיאות כתיב בפרק?", "he", "chapter-editing-passes")]
    public void AParaphrasedQuestion_NowRanksTheGuideThatAnswersIt_First(
        string question, string language, string expectedId)
    {
        var corpus = ProductChatCorpusTests.LoadRealCorpus();
        Assert.NotEmpty(corpus.Documents);

        var tokens = GuideSelector.Tokenize(question);
        var answering = Assert.Single(corpus.Documents, d => d.Id == expectedId && d.Lang == language);
        Assert.True(GuideSelector.Score(tokens, answering, language) > 0,
            "the guide that answers the paraphrase must SCORE for it, not arrive by tie-break.");

        var selected = GuideSelector.Select(question, corpus.Documents, language);

        Assert.Equal(GuideSelector.DefaultCount, selected.Count);
        Assert.Equal(expectedId, selected[0].Id);
        Assert.Equal(language, selected[0].Lang);
    }

    /// <summary>
    /// Whole selections, id by id and in order, so a synonym that displaced a guide fails here rather than
    /// surfacing as a subtly worse answer. A Hebrew row's tokens hit the table (<c>לייבא -> ייבוא</c>), so
    /// an already-correct selection the table can touch is pinned too, not only ones it cannot.
    ///
    /// <para>The English rows repeat <see cref="AnEnglishSelection_IsUnchanged_IncludingTheWrongLanguageTwinF3StillTakesASlot"/>'s
    /// pins on purpose: that test guards the inflection bound, this one the synonym table.</para>
    /// </summary>
    [Theory]
    [InlineData("How do I import a manuscript?", "en",
        "import[en]|faq[en]|import[he]|workflow-overview[en]")]
    [InlineData("How do I run the Literary pass on a chapter?", "en",
        "chapter-editing-passes[en]|faq[en]|book-setup-and-intelligence[en]|chapter-editing-passes[he]")]
    // The Latin token "pagedraft" matches book-setup-and-intelligence[en]'s H1 exactly and takes the last
    // slot at the cross-language penalty for the Hebrew question below, pinned rather than hidden. The table
    // has no key for that token, so the synonym tolerance cannot touch it.
    [InlineData("אילו סוגי קבצים אפשר לייבא ל-PageDraft?", "he",
        "import[he]|book-setup-and-intelligence[he]|faq[he]|book-setup-and-intelligence[en]")]
    [InlineData("איך מריצים מעבר על פרק?", "he",
        "chapter-editing-passes[he]|faq[he]|book-setup-and-intelligence[he]|workflow-overview[he]")]
    // A question whose tokens reach the table ("לקובץ" strips its clitic to the key "קובץ"). Pinned so a
    // synonym change cannot silently change which guides the model is shown for it.
    [InlineData("איך אני מייצא את הספר שלי לקובץ EPUB?", "he",
        "export[he]|book-setup-and-intelligence[he]|whole-book-review[he]|faq[he]")]
    public void TheseWholeSelections_AreUnchangedByTheSynonymTolerance(
        string question, string language, string expected)
    {
        var corpus = ProductChatCorpusTests.LoadRealCorpus();
        Assert.NotEmpty(corpus.Documents);

        Assert.Equal(
            expected.Split('|'),
            GuideSelector.Select(question, corpus.Documents, language)
                .Select(d => $"{d.Id}[{d.Lang}]").ToArray());
    }

    /// <summary>
    /// The synonym counterpart of
    /// <see cref="AnExactHeadingMatch_OutranksAnInflectedOne_AndTheyAreNeverBothCounted"/>: a guide whose
    /// heading carries the author's own word outranks one reachable only by synonym, even when the
    /// tie-break favours the other.
    /// </summary>
    [Fact]
    public void AnExactHeadingMatch_OutranksASynonymOne_AndTheyAreNeverBothCounted()
    {
        var exact = Doc("exact", "en", 90, "Where to start");
        var synonym = Doc("synonym", "en", 10, "How to run a pass");

        var selected = GuideSelector.Select("start", new[] { exact, synonym }, "en", count: 2);

        // `synonym` has the LOWER numeric prefix, so an equal score would put it first. It does not.
        Assert.Equal("exact", selected[0].Id);
        Assert.True(GuideSelector.InflectedHeadingWeight > GuideSelector.SynonymHeadingWeight);
        Assert.True(GuideSelector.SynonymHeadingWeight > GuideSelector.FrontmatterWeight);

        // A heading carrying BOTH the word and its synonym is worth one exact match, not both.
        var both = Doc("both", "en", 20, "Where to start", "How to run a pass");
        Assert.Equal(GuideSelector.HeadingWeight, GuideSelector.Score(GuideSelector.Tokenize("start"), both, "en"),
            precision: 9);
    }

    /// <summary>
    /// The synonym expansion reaches headings only, never the frontmatter <c>id</c>/<c>stage</c>. Those
    /// slugs are English on both halves of an en/he pair, so an expansion reaching them would give an
    /// English question a new path to a Hebrew twin.
    /// </summary>
    [Fact]
    public void TheSynonymTolerance_NeverReachesTheFrontmatter_OnlyTheHeadings()
    {
        var frontmatterOnly = Doc("import", "en", 10, "Something else entirely");
        var headingOnly = Doc("other", "en", 20, "What import accepts");

        var tokens = GuideSelector.Tokenize("upload");

        Assert.Equal(GuideSelector.SynonymHeadingWeight, GuideSelector.Score(tokens, headingOnly, "en"), precision: 9);
        Assert.Equal(0.0, GuideSelector.Score(tokens, frontmatterOnly, "en"), precision: 9);
    }

    /// <summary>
    /// On the real corpus, no English guide enters a Hebrew selection at any position. The Hebrew half has
    /// 7 guides against N of 4, so same-language material fills every slot; if that stops being true, it
    /// shows here.
    /// </summary>
    [Fact]
    public void TheRealCorpus_NeverPutsAnEnglishGuideInAHebrewSelection()
    {
        var corpus = ProductChatCorpusTests.LoadRealCorpus();
        var questions = new[]
        {
            "איך מייצאים את הספר?",
            "מה ההבדל בין הגהה לעריכת שורה?",
            "מתי סקירת הספר השלם יוצאת מעדכניות?",
            "איך מתקנים חלוקה לא נכונה לפרקים?"
        };

        var everySelection = questions
            .Select(q => GuideSelector.Select(q, corpus.Documents, "he"))
            .ToList();

        // The population, asserted before the "none is bad" sweep below.
        Assert.Equal(questions.Length, everySelection.Count);
        Assert.All(everySelection, s => Assert.Equal(GuideSelector.DefaultCount, s.Count));

        foreach (var selection in everySelection)
            Assert.All(selection, d => Assert.Equal("he", d.Lang));
    }
}
