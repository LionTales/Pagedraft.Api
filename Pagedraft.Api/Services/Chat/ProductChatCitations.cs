namespace Pagedraft.Api.Services.Chat;

/// <summary>
/// Pure extraction of the citation line the grounding prompt asks the model to end with. It parses the
/// refs the answer USED: the carried set says only what retrieval picked, not what the answer was built from.
///
/// <para>A citation can only NARROW: what it names is intersected with the refs this turn carried. A miss
/// (no line, or nothing carried named) returns the <see cref="MissPolicy"/>'s answer, by default the whole
/// carried set. <c>ProductChatService</c> passes <see cref="MissPolicy.CiteNothingWhenNothingIsNamed"/> on
/// <see cref="ChatRoute.Product"/> alone, whose licensed refusal would otherwise sit above chips that
/// contradict it: a route policy, never a prose test. Book keeps the fallback (the chips let an author
/// check an answer against the manuscript); Union stays the status quo a misroute lands on.</para>
///
/// <para>Two shapes: a WHOLE-LINE label, read leniently because position proves intent, and an INLINE
/// trailing one, which must pass all three guards (A to C, at their site). A label mid-sentence is
/// never chased: a leaked label is cosmetic, a deleted sentence is not.</para>
///
/// <para>Every strip keeps two rules: never delete something that could be a sentence, and never return
/// an empty answer (a removal that would leave nothing returns the original). Each strip is described at
/// its site.</para>
/// </summary>
public static class ProductChatCitations
{
    /// <summary>
    /// Every label this parser will accept, in both languages and both vocabularies.
    ///
    /// <para>The book-aware prompt asks for "Sources": asking a model to list <c>chapter-brief:7</c> under
    /// a label that reads "Guides" is a contradiction it resolves by listing guides. The "Guides" pair stays
    /// accepted so a model falling back to the older wording out of habit still parses.</para>
    /// </summary>
    private static readonly string[] Labels = { "guides:", "מדריכים:", "sources:", "מקורות:" };

    /// <summary>
    /// THE POLICY A CALLER PASSES TO SAY "A REPLY ON THIS ROUTE MAY LEGITIMATELY HAVE USED NOTHING".
    /// With <see cref="FallBackToTheCarriedSet"/> - the default - a
    /// miss returns the full acceptable set, which is the fail-safe. With
    /// <see cref="CiteNothingWhenNothingIsNamed"/> a miss returns no references at all.
    ///
    /// <para>Read the class summary for why exactly one route turns it on.</para>
    /// </summary>
    public enum MissPolicy
    {
        /// <summary>Degrade to "here is everything this turn was given".</summary>
        FallBackToTheCarriedSet = 0,

        /// <summary>Publish no reference, because the reply named none.</summary>
        CiteNothingWhenNothingIsNamed = 1,
    }

    /// <summary>
    /// What a reply that named nothing cites under <see cref="MissPolicy.CiteNothingWhenNothingIsNamed"/>.
    /// It is <see cref="Array.Empty{T}()"/> and not a fresh list, because a caller must never be able to add
    /// a reference to a turn that named none.
    /// </summary>
    internal static readonly IReadOnlyList<string> NoReferences = Array.Empty<string>();

    /// <summary>
    /// How much text after an INLINE label may be treated as the citation. A real citation is a short
    /// list of slugs; this bounds the blast radius of any mis-parse to a fragment rather than a
    /// paragraph, which is the "bound the SHAPE, not just the content" lesson from the fail-safe
    /// repairs elsewhere in this codebase. Generous next to the real worst case (four ids plus
    /// separators is well under 100 characters).
    /// </summary>
    internal const int MaxInlineCitationChars = 200;

    /// <summary>
    /// Splits <paramref name="answer"/> into the prose the user sees and the guide ids it cited.
    /// The overload for a caller that has only guides.
    /// </summary>
    public static (string Answer, IReadOnlyList<string> GuideIds) Extract(
        string answer, IReadOnlyList<GuideDocument> selected)
        // Distinct because an en/he twin pair shares one id: "export" must not be listed twice.
        => Extract(answer, selected.Select(d => d.Id).Distinct(StringComparer.OrdinalIgnoreCase).ToList());

    /// <summary>
    /// Splits <paramref name="answer"/> into the prose the user sees and the references it cited.
    ///
    /// <para>A reference is a guide id (<c>export</c>) or a book-artifact ref (<c>chapter-brief:7</c>,
    /// <c>finding:&lt;guid&gt;</c>, <c>register</c>, <c>status:review</c>, <c>chapter-text:7</c>); both go
    /// through the same intersection with <paramref name="acceptableRefs"/>, so a citation can only NARROW
    /// what the prompt carried. Pass the refs that SURVIVED the budget trim, so a trimmed-away artifact
    /// leaves no citation behind. References come back in selection order, not the model's, so the client
    /// renders a stable list. Every way of naming nothing returns <paramref name="onMiss"/>'s answer.</para>
    /// </summary>
    /// <param name="onMiss">
    /// What to publish when the reply named no reference this turn carried (see the class summary).
    /// </param>
    public static (string Answer, IReadOnlyList<string> References) Extract(
        string answer,
        IReadOnlyList<string> acceptableRefs,
        MissPolicy onMiss = MissPolicy.FallBackToTheCarriedSet)
    {
        var selectedIds = acceptableRefs
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        // THE ONE PLACE THE POLICY IS READ. Every miss below returns this local, so the two arms cannot
        // drift apart one return at a time.
        IReadOnlyList<string> missResult =
            onMiss == MissPolicy.CiteNothingWhenNothingIsNamed ? NoReferences : selectedIds;

        if (string.IsNullOrWhiteSpace(answer)) return (answer, missResult);

        var lines = answer.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');

        var last = lines.Length - 1;
        while (last >= 0 && string.IsNullOrWhiteSpace(lines[last])) last--;
        if (last < 0) return (answer, missResult);

        var (head, cited, wholeLine) = SplitCitation(lines[last], selectedIds);

        if (cited != null)
        {
            // Intersect with the selection, preserving SELECTION order, so the citation can only ever
            // narrow what the answer was given, never widen it. This is the ONE line that guarantees the
            // safety property, and both accepted shapes go through it.
            var accepted = selectedIds
                .Where(id => cited.Any(c => string.Equals(c, id, StringComparison.OrdinalIgnoreCase)))
                .ToList();

            if (accepted.Count > 0)
            {
                var kept = string.Join("\n", lines.Take(last).Append(head)).TrimEnd();
                // Never-empty: a removal that would leave nothing returns the original answer.
                return (kept.Length == 0 ? answer : kept, accepted);
            }

            // A WHOLE-LINE CITATION NAMING A REF THAT WAS NEVER CARRIED IS A FABRICATION: remove the line
            // (the refs are the miss result), but only when a token has a shape no prose in either language
            // produces (LooksFabricated). Deleting a line the reader might be reading is the worse failure,
            // so "Guides: none of them cover this" stays where it is.
            //
            // Known residual, left open: with an EMPTY acceptable set (the General route, or a withheld
            // English Product turn) a habitual "Guides: export" cites nothing but is still published,
            // because `export` has a word's shape and LooksFabricated tests the token, not the turn. Do not
            // widen the strip to "the set was empty": that also deletes "Guides: none of them cover this".
            // Wait for a measured instance and a discriminator built from it.
            if (wholeLine && cited.Any(c => LooksFabricated(c, selectedIds)))
            {
                var stripped = string.Join("\n", lines.Take(last)).TrimEnd();
                // Never-empty: a removal that would leave nothing returns the original answer.
                return (stripped.Length == 0 ? answer : stripped, missResult);
            }

            // AN EMPTY WHOLE-LINE CITATION ("Guides:", "Guides: ,", "Guides: ***") IS STRIPPED. Tokenize
            // returns an empty list, not null, so it gets past `cited != null` with no token for the
            // fabrication strip above to judge, and would otherwise be published verbatim. Safe: position
            // proved the line is a citation and the tail holds no word ("Guides: none of them cover this"
            // keeps its tokens and stays). The refs returned are the miss result. Never-empty, as at every
            // strip here: a removal that would leave nothing returns the original answer.
            if (wholeLine && cited.Count == 0)
            {
                var withoutEmpty = string.Join("\n", lines.Take(last)).TrimEnd();
                return (withoutEmpty.Length == 0 ? answer : withoutEmpty, missResult);
            }

            return (answer, missResult);
        }

        // A CITATION LINE THE MODEL THEN KEPT WRITING PAST. The parser reads the LAST line, so
        // a model that emits its citation line and then adds another paragraph strands the line in the
        // middle of the answer, where it is scaffolding the reader has to skip. Position proves nothing
        // there, so the SHAPE has to, and the bar is the strictest one in this class: the line must be
        // the label and NOTHING but refs this turn actually carried.
        //
        // No stranded line either means the reply named nothing, so it gets the miss result. A product
        // refusal usually ends here with no citation line, which is why the product route passes
        // CiteNothingWhenNothingIsNamed instead of putting the whole selection's chips under it.
        var stranded = StrandedCitationLine(lines, last, selectedIds);
        if (stranded < 0) return (answer, missResult);

        var strandedTokens = StrictTokens(TailOf(lines[stranded]), selectedIds)!;
        var strandedRefs = selectedIds
            .Where(id => strandedTokens.Any(c => string.Equals(c, id, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        var withoutStranded = string.Join(
            "\n", lines.Where((_, i) => i != stranded)).TrimEnd();

        // Never-empty: a removal that would leave nothing returns the original answer.
        return (withoutStranded.Length == 0 ? answer : withoutStranded,
                strandedRefs.Count == 0 ? missResult : strandedRefs);
    }

    /// <summary>
    /// True when <paramref name="token"/> was NOT carried this turn and has a shape no sentence in either
    /// language produces: a book-artifact ref (<c>chapter-brief:5</c>, <c>status:review</c>) or a guide id
    /// carrying a heading anchor (<c>whole-book-review#some-heading</c>). Both are exactly the fabricated
    /// shapes observed reaching the reader, and neither can be a word.
    /// </summary>
    private static bool LooksFabricated(string token, IReadOnlyList<string> selectedIds)
    {
        if (selectedIds.Any(id => string.Equals(id, token, StringComparison.OrdinalIgnoreCase)))
            return false;

        if (BookArtifactRefs.LooksLikeArtifactRef(token)) return true;

        var hash = token.IndexOf('#');
        return hash > 0 && hash < token.Length - 1;
    }

    /// <summary>
    /// The index of a citation line stranded BEFORE <paramref name="last"/>, or -1. The latest qualifying
    /// line wins, for the same reason <see cref="LastLabelIndex"/> takes the last label on a line.
    /// </summary>
    private static int StrandedCitationLine(string[] lines, int last, IReadOnlyList<string> selectedIds)
    {
        for (var i = last - 1; i >= 0; i--)
        {
            var cleaned = Clean(lines[i]);
            var label = LabelAtStart(cleaned);
            if (label == null) continue;

            var tokens = StrictTokens(cleaned[label.Length..], selectedIds);
            if (tokens is { Count: > 0 }) return i;
        }

        return -1;
    }

    /// <summary>The token tail of a line already known to open with a label.</summary>
    private static string TailOf(string line)
    {
        var cleaned = Clean(line);
        return cleaned[LabelAtStart(cleaned)!.Length..];
    }

    /// <summary>
    /// Splits the answer's last line into the prose that stays and the citation tokens that go, or
    /// returns a null token list when the line carries no citation this parser will accept.
    /// </summary>
    /// <returns>
    /// <c>WholeLine</c> says which of the two shapes matched, because the caller treats an EMPTY
    /// intersection differently for each: on the whole-line form position already proved the line is a
    /// citation, so a ref that was never carried is a fabricated citation rather than a sentence.
    /// </returns>
    private static (string Head, List<string>? Cited, bool WholeLine) SplitCitation(
        string line, IReadOnlyList<string> selectedIds)
    {
        // (1) WHOLE-LINE form. Its position is the evidence, so the tail is parsed leniently.
        var cleaned = Clean(line);
        var label = LabelAtStart(cleaned);
        if (label != null)
            return (string.Empty, Tokenize(cleaned[label.Length..]), true);

        // (2) INLINE TRAILING form. No positional evidence, so every guard below must hold.
        var at = LastLabelIndex(line, out var inlineLabel);
        if (at < 0) return (line, null, false);

        // GUARD A - the label must not be glued to a word. "in the guides:" and the Hebrew prefixed
        // forms "המדריכים:" / "במדריכים:" are ordinary prose, and this is what tells them apart from a
        // citation that follows a sentence terminator, a bracket or markdown emphasis.
        var head = line[..at].TrimEnd();
        if (head.Length > 0 && char.IsLetterOrDigit(head[^1])) return (line, null, false);

        var tail = line[(at + inlineLabel.Length)..];

        // GUARD B - bound the shape, so a mis-parse can never swallow a paragraph.
        if (tail.Length > MaxInlineCitationChars) return (line, null, false);

        // GUARD C - EVERY token must be a guide this turn actually selected, or the one tolerated piece
        // of scaffolding: a parenthesised two-letter language tag, which a model adds to tell the en/he
        // members of a twin pair apart because they share one id. A trailing sentence ("Guides: export
        // is the one that covers this") therefore still parses as prose, not as a citation, and a
        // citation mixing a real id with a hallucinated one is still refused whole rather than
        // half-trusted. Refusal costs only the fallback: label left in, full selection returned.
        //
        // The tag is classified from the RAW token, before Clean() strips its brackets, and is DROPPED
        // rather than collected - "en"/"he" are not guide ids and can never reach the cited list.
        var cited = StrictTokens(tail, selectedIds);

        // Tags alone name no guide, so there is nothing to narrow to and nothing to strip. (Extract's
        // empty-intersection fallback would also catch this; the guard keeps SplitCitation's own
        // contract honest - a non-null token list always names at least one real guide.)
        if (cited is not { Count: > 0 }) return (line, null, false);

        return (TrimTrailingScaffold(head), cited, false);
    }

    /// <summary>
    /// Guard C as a reusable test: the tokens of <paramref name="tail"/> when EVERY one of them is a ref
    /// this turn actually carried or the one tolerated language tag, and null the moment one is neither.
    /// Extracted rather than duplicated because the stranded-line scan needs exactly this bar and a second
    /// copy of it is a second place for the tolerance to drift.
    /// </summary>
    private static List<string>? StrictTokens(string tail, IReadOnlyList<string> selectedIds)
    {
        var cited = new List<string>();

        foreach (var raw in SplitTokens(tail))
        {
            var token = Clean(raw);
            if (token.Length == 0) continue;

            if (selectedIds.Any(id => string.Equals(id, token, StringComparison.OrdinalIgnoreCase)))
            {
                cited.Add(token);
                continue;
            }

            if (IsLanguageTag(raw)) continue;

            return null;
        }

        return cited;
    }

    private static readonly char[] TokenSeparators = { ',', ';', '،', '/', '|', ' ', '\t' };

    private static List<string> SplitTokens(string tail)
        => tail.Split(TokenSeparators, StringSplitOptions.RemoveEmptyEntries).ToList();

    private static List<string> Tokenize(string tail)
        => SplitTokens(tail)
            .Select(Clean)
            .Where(t => t.Length > 0)
            .ToList();

    /// <summary>
    /// True only for the exact shape <c>(xx)</c> - two ASCII letters in round brackets - allowing the
    /// markdown emphasis and sentence punctuation a model may wrap it in. Deliberately a SHAPE test and
    /// not a "anything in brackets" test: widening it to <c>(section 3)</c> or <c>(guide)</c> would let
    /// Guard C accept a trailing prose sentence, which is the one thing it exists to refuse.
    /// </summary>
    private static bool IsLanguageTag(string rawToken)
    {
        var t = rawToken.Trim().Trim('*', '_', '`', '"', '\'', '.', ' ', '\t');

        return t.Length == 4
            && t[0] == '(' && t[3] == ')'
            && char.IsAsciiLetter(t[1]) && char.IsAsciiLetter(t[2]);
    }

    private static string? LabelAtStart(string line)
        => Labels.FirstOrDefault(l => line.StartsWith(l, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// True when <paramref name="line"/> is a citation line BY POSITION: the whole-line shape this parser
    /// owns, including a refused one it leaves in place. <see cref="ProductChatInternalLabels"/> calls it
    /// so its prose strip skips the one line that is supposed to carry refs; sharing the test keeps the two
    /// layers agreeing on what a label is. The inline trailing shape is not covered: that label ends a
    /// sentence the author reads, which is prose.
    /// </summary>
    internal static bool OpensWithCitationLabel(string line)
        => LabelAtStart(Clean(line)) != null;

    /// <summary>
    /// Index of the LAST label occurrence on the line (a model that names two labels, or repeats one,
    /// meant the final one), or -1. Matching is case-insensitive throughout; Hebrew has no case, so the
    /// looser comparison costs the Hebrew labels nothing.
    /// </summary>
    private static int LastLabelIndex(string line, out string label)
    {
        label = Labels[0];
        var best = -1;

        foreach (var candidate in Labels)
        {
            var at = line.LastIndexOf(candidate, StringComparison.OrdinalIgnoreCase);
            if (at > best) { best = at; label = candidate; }
        }

        return best;
    }

    /// <summary>Strips the markdown emphasis / list punctuation a model routinely wraps a line in,
    /// so <c>**Guides:** faq</c> and <c>- Guides: faq</c> read the same as <c>Guides: faq</c>.</summary>
    private static string Clean(string text)
        => text.Trim().Trim('*', '_', '#', '`', '-', '.', ' ', '\t', '"', '\'', '[', ']', '(', ')').Trim();

    /// <summary>
    /// Removes the punctuation that OPENED the stripped citation ("Some prose. (" -> "Some prose."),
    /// while keeping the sentence's own terminator. Only opening/emphasis characters are trimmed, so a
    /// full stop, a question mark or a Hebrew word ending the prose survives untouched.
    /// </summary>
    private static string TrimTrailingScaffold(string head)
        => head.TrimEnd('*', '_', '`', '(', '[', '{', '"', '\'', '-', ' ', '\t');
}
