using System.Text.RegularExpressions;

namespace Pagedraft.Api.Services.Chat;

/// <summary>
/// PURE removal of the prompt's own INTERNAL tokens from the answer prose the author reads: the BOOK
/// section's chapter labels (<c>[CHAPTER 7, whole chapter]</c>, <c>[CHAPTER 7 EXCERPT, not the whole
/// chapter]</c>) and wire refs (<c>chapter-text:7</c>, <c>finding:&lt;guid&gt;</c>), which the model
/// quotes as a parenthetical gloss on a clause that already says the thing. A rendering fix, not a prompt
/// fix: a prohibition has to name the token it forbids, and naming it re-teaches it. It changes what the
/// author SEES, not what the model EMITS. The leak evidence and the passes removed for want of it are in
/// <c>docs/PRODUCT_CHAT_PROMPT_ATTEMPTS.md</c>; read it before adding a rule.
///
/// <para>THREE SHAPES AND NO MORE, each built from measured leaks: (1) a bracketed internal label, (2) a
/// bracket group whose content is internal tokens plus at most <see cref="MaxResidueWords"/> connective
/// words, removed whole with its brackets, and (3) a bare slug. Every rule is scoped to a removal's own
/// neighbourhood, never to the line: a line-wide rule reaches the author's own text. The slug test is
/// <see cref="BookArtifactRefs.LooksLikeArtifactRef"/>, not a second grammar, so a new prefixed ref type
/// is stripped the day it is rendered; a keyless one needs its own regex (as <see cref="BareBookBrief"/>).</para>
///
/// <para>DECISION 1. A label the model quoted wrong (<c>בפרק 7 (כפי שמצויין בכותרת [CHAPTER 6])</c>) is
/// removed, never corrected: the sentence's own number is the one the author asked about.</para>
///
/// <para>DECISION 2. A parenthetical of tokens plus at most two words goes whole: two words is the
/// connective that introduced the token (<c>(מצא פתיחה: finding:...)</c>); three is a clause the author can
/// read, so it keeps its words and loses only the token. Keeping a clause is the safe direction.</para>
///
/// <para>DECISION 3, a bracket pair. Brackets go only in pairs (a whole group or a whole label), so this
/// strip cannot orphan a bracket and never repairs unmatched brackets: those are the model's own.</para>
///
/// <para>DECISION 4, what is never stripped: <c>whole chapter</c>/<c>excerpt</c> anywhere except inside a
/// round bracket group that goes whole (the grounding clause tells the model to say them, so "I only have
/// part of this chapter" is the instruction working); <c>register</c> and <c>history</c>, in any wrapper
/// (ordinary nouns and the product's own feature names); and a line that OPENS with a citation label,
/// which <c>ProductChatCitations</c> owns end to end. An inline trailing label is stripped.</para>
///
/// <para>DECISION 5. A removal takes delimiters and whitespace, never a word: a wrapper it emptied goes
/// with it, and whitespace stranded against a closer goes (in CommonMark a space-preceded closer never
/// closes). A markdown link whose target is an internal ref is unlinked, its text kept.</para>
///
/// <para>DECISION 6, never empty. When a strip would leave the answer no letter or digit, the ORIGINAL
/// comes back untouched and its tokens are reported as kept, not removed: leaving jargon in beats returning
/// nothing. A list item that would shrink to a bare marker is left whole the same way
/// (<see cref="IsBareListMarker"/>). All or nothing: this layer has no basis for choosing which words of a
/// sentence the author gets.</para>
///
/// <para>A14, a code span. A FENCED block is skipped whole, as <c>ProductChatPunctuation.Repair</c> skips
/// it. A bare INLINE span is NOT protected, deliberately: a wire ref in backticks is a leak in styling,
/// not a code example, and it goes with its backticks, because a stray backtick would flip
/// <c>ProductChatPunctuation</c>'s code-span parity, which is never reset at a newline.</para>
///
/// <para>A11, a bidi control. A removal takes only the controls it orphans, applied where every removal
/// enters the list (<c>Cut</c> in <see cref="StripLine"/>); see <see cref="ExpandOverOrphanedBidiMarks"/>.</para>
///
/// <para>A gate scores the returned answer as what the author sees, and reads the model's own rate as
/// removed plus kept from <see cref="Strip(string?, out int)"/>. There is no pre-strip prose channel:
/// <c>ProductChatService</c> logs no question or answer text, a privacy posture a debug switch would break,
/// so a gate that needs pre-strip text obtains it on its own path.</para>
/// </summary>
public static class ProductChatInternalLabels
{
    /// <summary>
    /// The most a whole-parenthetical removal may ever delete, well above any measured gloss. Anything
    /// longer keeps its brackets and loses only its tokens, so a mis-classified parenthetical can never
    /// cost a paragraph. Same "bound the SHAPE, not just the content" rule as
    /// <c>ProductChatCitations.MaxInlineCitationChars</c>.
    /// </summary>
    internal const int MaxGroupChars = 200;

    /// <summary>
    /// The most residual words a parenthetical may hold and still be removed whole. See the type's
    /// DECISION 2: at two, the residue is the connective that introduced the token; at three it is a
    /// clause.
    /// </summary>
    internal const int MaxResidueWords = 2;

    /// <summary>
    /// The whole/excerpt vocabulary <see cref="BookArtifactBlocks.WholeChapterLabelFormat"/> and
    /// <see cref="BookArtifactBlocks.ExcerptLabelFormat"/> put in front of the model, longest first so a
    /// match takes the longest form. These are stripped ONLY as a gloss (DECISION 4); the same words in
    /// running prose are the instruction working.
    /// </summary>
    private static readonly string[] LabelFragments =
    {
        "not the whole chapter", "whole chapter", "excerpt"
    };

    /// <summary>
    /// The bracketed chapter label, in the English form the blocks actually render and in the Hebrew form
    /// a model translating it would write. The tail is bounded and may not cross a bracket or a newline,
    /// so this can only ever consume a label-sized fragment.
    /// </summary>
    private static readonly Regex BracketedLabel = new(
        @"\[\s*(?:CHAPTER|פרק)\s*\d+[^\]\r\n]{0,40}\]",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// A <c>&lt;word&gt;:&lt;key&gt;</c> candidate. SHAPE ONLY - whether it is a ref is decided by
    /// <see cref="BookArtifactRefs.LooksLikeArtifactRef"/>, which owns the vocabulary.
    /// </summary>
    private static readonly Regex SlugCandidate = new(
        @"(?<![A-Za-z0-9\-:/])[A-Za-z][A-Za-z\-]*:[A-Za-z0-9][A-Za-z0-9\-]*(?![A-Za-z0-9\-])",
        RegexOptions.CultureInvariant);

    /// <summary>The one keyless ref whose shape no sentence produces, so it needs no wrapper to be safe.</summary>
    private static readonly Regex BareBookBrief = new(
        @"(?<![A-Za-z0-9\-])book-brief(?![A-Za-z0-9\-])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// A markdown link. DECISION 5: the text half is the only half a reader sees, so a link whose target
    /// is an internal ref is unlinked and never deleted, and its text brackets are not a label. Both halves
    /// must be NON-EMPTY: <c>[](x)</c> has no author-facing half to protect, and treating it as a link
    /// would make the removal of its <c>[</c> overlap the seam repair that follows it.
    /// </summary>
    private static readonly Regex MarkdownLink = new(
        @"\[(?<text>[^\[\]\r\n]+)\]\((?<target>[^()\r\n]+)\)",
        RegexOptions.CultureInvariant);

    /// <summary>
    /// The emphasis delimiters a removal may consume (DECISION 5). Backtick and asterisk only: underscore
    /// is not excluded by <see cref="SlugCandidate"/>'s own lookahead, so treating it as a delimiter would
    /// let a removal reach into a word.
    /// </summary>
    private const string WrapperChars = "`*";

    private static readonly Regex ResidueWord = new(@"[\p{L}\p{N}]+", RegexOptions.CultureInvariant);

    /// <summary>
    /// A fenced code block's opening or closing line: three or more backticks or tildes, with up to three
    /// leading spaces, the same shape CommonMark itself uses. Checked per line in
    /// <see cref="Strip(string?, out int)"/>, because a fence spans lines and <see cref="StripLine"/> sees
    /// one. A14, the split code-span policy (fenced skipped, bare inline stripped), is stated on the type.
    /// </summary>
    private static readonly Regex FenceDelimiter = new(
        @"^[ \t]{0,3}(`{3,}|~{3,})", RegexOptions.CultureInvariant);

    private static bool IsFenceDelimiter(string line) => FenceDelimiter.IsMatch(line);

    /// <summary>
    /// The bidi control characters (Unicode category Cf) a removal must reason about (A11), in three
    /// classes that do not behave alike; a rule written for one and applied to all is wrong.
    /// <list type="bullet">
    ///   <item>IMPLICIT MARKS - LRM, RLM, ALM. They open and close nothing and act only on the neutrals
    ///   beside them, so taking one that touches a removal can leave nothing unbalanced.</item>
    ///   <item>EMBEDDINGS AND OVERRIDES - LRE, RLE, LRO, RLO, each closed by PDF. An initiator left open
    ///   steers every character after it; a PDF taken from surviving text leaves its initiator open.</item>
    ///   <item>ISOLATES - LRI, RLI, FSI, closed by PDI and only by PDI: a PDF does not close an LRI.</item>
    /// </list>
    /// <para>A mark INSIDE a removal goes with the span, and <see cref="ResidueWord"/> does not count it as
    /// a word. A mark before the digits of a <c>[CHAPTER 7]</c> label fails safe: <see cref="BracketedLabel"/>'s
    /// <c>\s</c> does not match a Cf character, so the label is left alone. A mark after the digits is
    /// matched by the label's tail and goes with the label.</para>
    /// </summary>
    private static bool IsImplicitMark(char c) =>
        c is '\u200E' or '\u200F' or '\u061C';             // LRM, RLM, ALM

    /// <inheritdoc cref="IsImplicitMark"/>
    private static bool IsEmbeddingInitiator(char c) =>
        c is '\u202A' or '\u202B' or '\u202D' or '\u202E'; // LRE, RLE, LRO, RLO

    /// <inheritdoc cref="IsImplicitMark"/>
    private static bool IsIsolateInitiator(char c) =>
        c is '\u2066' or '\u2067' or '\u2068';             // LRI, RLI, FSI

    /// <summary>Closes an embedding or an override, and only those.</summary>
    private const char PopDirectionalFormatting = '\u202C';

    /// <summary>Closes an isolate, and only an isolate.</summary>
    private const char PopDirectionalIsolate = '\u2069';

    private static bool IsInitiator(char c) => IsEmbeddingInitiator(c) || IsIsolateInitiator(c);

    private static bool IsTerminator(char c) =>
        c == PopDirectionalFormatting || c == PopDirectionalIsolate;

    private static char TerminatorFor(char initiator) =>
        IsIsolateInitiator(initiator) ? PopDirectionalIsolate : PopDirectionalFormatting;

    private static bool OpensWhat(char c, char terminator) =>
        terminator == PopDirectionalIsolate ? IsIsolateInitiator(c) : IsEmbeddingInitiator(c);

    /// <summary>
    /// Removes the internal tokens that reached the prose, returning the cleaned answer and HOW MANY were
    /// removed. The count is the observability half of this layer, for the same reason
    /// <see cref="ProductChatPunctuation.Repair"/> returns one: a silent rewrite of model output that says
    /// nothing ships its own failures invisibly. It is a count, never the text.
    ///
    /// <para>Callers that log take the <see cref="Strip(string?, out int)"/> overload, because a refusal to
    /// empty the answer (DECISION 6) is invisible in this pair: it looks exactly like a clean answer.</para>
    /// </summary>
    public static (string Text, int Removed) Strip(string? answer) => Strip(answer, out _);

    /// <summary>
    /// As <see cref="Strip(string?)"/>, and reports the refusals DECISION 6 makes. When removing the tokens
    /// would leave the reader nothing, the original comes back verbatim with <c>Removed</c> 0; a list item
    /// that would shrink to a bare marker is left whole. <paramref name="keptToAvoidEmptying"/> counts the
    /// tokens LEFT IN for either reason. <c>Removed</c> is what changed under the author's eyes; the two
    /// summed are what the MODEL emitted, the only pre-strip rate there is, so a refusal is neither folded
    /// into <c>Removed</c> nor dropped.
    /// </summary>
    public static (string Text, int Removed) Strip(string? answer, out int keptToAvoidEmptying)
    {
        keptToAvoidEmptying = 0;
        if (string.IsNullOrEmpty(answer)) return (answer ?? string.Empty, 0);
        var lines = answer.Split('\n');
        var removed = 0;
        var keptByALine = 0;
        var inFencedBlock = false;

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];

            // Keep the physical line ending untouched: this may run on text ProductChatCitations returned
            // verbatim (it only normalises the answer it actually modified).
            var carriageReturn = line.EndsWith('\r');
            if (carriageReturn) line = line[..^1];

            // A14: A FENCED CODE BLOCK IS CONTENT, NOT PROSE, as ProductChatPunctuation.Repair also holds;
            // the two layers must agree on it. The delimiter line only flips the state; nothing between a
            // pair of them reaches StripLine.
            if (IsFenceDelimiter(line))
            {
                inFencedBlock = !inFencedBlock;
            }
            // THE CITATION LINE IS NOT OURS (DECISION 4). Position already decided its fate one layer up.
            else if (!inFencedBlock && !ProductChatCitations.OpensWithCitationLabel(line))
            {
                var (cleaned, count, kept) = StripLine(line);
                line = cleaned;
                removed += count;
                keptByALine += kept;
            }

            lines[i] = carriageReturn ? line + '\r' : line;
        }

        // A LINE-LEVEL REFUSAL IS STILL A REFUSAL (DECISION 6 at a smaller scope): a list item left whole
        // because stripping it would leave a bare marker reports its tokens as kept, or an answer whose only
        // leak was such an item would read as clean with both counts 0.
        if (removed == 0)
        {
            keptToAvoidEmptying = keptByALine;
            return (answer, 0);
        }

        var stripped = string.Join("\n", lines);

        // DECISION 6, THE BELT. An answer that was all gloss ("(EXCERPT)" alone) strips to nothing, the one
        // output this layer must never produce. The ORIGINAL comes back, jargon included, with its tokens
        // reported as KEPT. The braces are ProductChatService's own emptiness check after every rewrite.
        if (!HasSomethingToRead(stripped))
        {
            keptToAvoidEmptying = removed + keptByALine;
            return (answer, 0);
        }

        keptToAvoidEmptying = keptByALine;
        return (stripped, removed);
    }

    /// <summary>
    /// Whether an answer still holds a WORD. Not <c>IsNullOrWhiteSpace</c>: the one-line answers this guard
    /// exists for do not all strip to blank. <c>"(EXCERPT)."</c> strips to <c>"."</c> and <c>"*   (EXCERPT)"</c>
    /// to its own bullet, and a card holding a full stop is as empty to a reader as a card holding nothing.
    /// A letter or a digit is the floor, and no answer written in either language can fail it, so this can
    /// only ever fire on text that was entirely internal.
    /// </summary>
    private static bool HasSomethingToRead(string text)
    {
        foreach (var c in text)
            if (char.IsLetterOrDigit(c)) return true;

        return false;
    }

    private static (string Text, int Removed, int Kept) StripLine(string line)
    {
        var links = MarkdownLink.Matches(line);
        var groups = Groups(line, links);
        var tokens = Tokens(line, groups, links);
        if (tokens.Count == 0) return (line, 0, 0);

        // Each removal is a half-open span. Whole-group removals subsume the tokens inside them, which is
        // why the token spans they cover are dropped rather than applied twice.
        var removals = new List<(int Start, int End)>();
        var covered = new bool[tokens.Count];
        var removed = 0;

        // A11 IS A RULE OF THE REMOVAL LIST, NOT OF ANY ONE PATH. Every removal this method makes goes
        // through Cut, so "a removal may not orphan the bidi controls it emptied" has ONE implementation and
        // a path added later inherits it. The one opt-out, `boundsSurvivingText`, is the markdown unlink:
        // its words survive, so the marks around them still bound text the author reads.
        void Cut(int start, int end, bool boundsSurvivingText = false)
            => removals.Add(boundsSurvivingText
                ? (start, end)
                : ExpandOverOrphanedBidiMarks(line, start, end));

        foreach (var group in groups)
        {
            var inside = new List<int>();
            for (var i = 0; i < tokens.Count; i++)
                if (tokens[i].Start >= group.ContentStart && tokens[i].End <= group.ContentEnd)
                    inside.Add(i);

            if (inside.Count == 0) continue;

            var residue = ResidueOf(line, group, inside.Select(i => (tokens[i].Start, tokens[i].End)));
            var wholeGroup = residue <= MaxResidueWords
                             && group.End - group.Start <= MaxGroupChars;

            if (!wholeGroup) continue;

            // DECISION 5 APPLIES TO THIS PATH TOO: a whole group takes the emphasis or backtick wrapper it
            // emptied, or `*(EXCERPT)*` leaves `**` (an emphasis run that never closes) and a stray backtick
            // pair flips ProductChatPunctuation's code-span parity, disabling its em-dash repair. Only a
            // BALANCED wrapper is taken: a one-sided delimiter is the model's own or this line's list
            // marker, and eating a bullet would defeat the bare-marker guard below.
            var (wrapStart, wrapEnd) = ExpandOverWrapperDelimiters(line, group.Start, group.End);
            var (cutStart, cutEnd) = wrapStart < group.Start && wrapEnd > group.End
                ? (wrapStart, wrapEnd)
                : (group.Start, group.End);

            // DECISION 5. This group is a markdown link's TARGET, so the brackets around the link's text
            // go with it and the text itself stays: `[chapter 1](chapter-text:0)` leaves `chapter 1`. That
            // is an UNLINK and not a deletion, which is why all THREE of its spans opt out of A11: the
            // marks around such a link bound the words that survive it, and `ראה <LRE>chapter 1<PDF>
            // בהמשך.` is the rendering those marks were written for.
            var link = LinkWhoseTargetIs(links, group);

            Cut(cutStart, cutEnd, link != null);
            if (link != null)
            {
                Cut(link.Index, link.Index + 1, true);
                Cut(group.Start - 1, group.Start, true);
            }

            foreach (var i in inside) covered[i] = true;
            removed += inside.Count;
        }

        for (var i = 0; i < tokens.Count; i++)
        {
            if (covered[i]) continue;

            // A LABEL FRAGMENT IS ONLY EVER REMOVED AS PART OF ITS WHOLE GROUP. Its group kept its
            // brackets, which means the group holds a clause the author can read, and deleting one word
            // out of a clause is the over-strip this class was narrowed to stop: `(an excerpt of chapter
            // 8)` would come back as `(an of chapter 8)`. Leaving the word is the safe direction.
            if (tokens[i].GroupOnly) continue;

            var (wrapStart, wrapEnd) = ExpandOverWrapperDelimiters(line, tokens[i].Start, tokens[i].End);
            Cut(wrapStart, wrapEnd);
            removed++;
        }

        if (removals.Count == 0) return (line, 0, 0);

        // The list marker is read off the line BEFORE anything is removed, so a strip at the head of the
        // line cannot leave the indentation it created behind (and cannot eat a bullet's own spacing).
        var prefix = ListPrefix.Match(line).Value;

        var text = Apply(line, removals, prefix.Length);
        var result = Tidy(text, prefix);

        // A list item whose ENTIRE content was internal tokens is left whole rather than collapsed to a bare
        // marker ("- chapter-text:0" -> "-"), an empty bullet to a reader and a broken item to a renderer:
        // DECISION 6's choice at the line. Its tokens are reported as KEPT, or the refusal reads as clean.
        if (IsBareListMarker(result, prefix)) return (line, 0, removed);

        return (result, removed, 0);
    }

    /// <summary>
    /// Whether stripping this line left nothing but its own list marker. Requires the <see cref="ListPrefix"/>
    /// match to have actually captured a bullet or ordinal glyph - a prefix of pure indentation is not a
    /// marker and an indented, now-empty line is not this case.
    /// </summary>
    private static bool IsBareListMarker(string result, string prefix)
    {
        var marker = prefix.TrimEnd(' ', '\t');
        if (marker.Length == 0) return false;

        var glyph = marker[^1];
        if (glyph != '-' && glyph != '*' && glyph != '+' && glyph != '.' && glyph != ')') return false;

        return result.TrimEnd(' ', '\t') == marker;
    }

    /// <summary>
    /// The markdown link whose TARGET is this group, or null. Matched on the group's own span so a
    /// parenthetical that merely follows a <c>]</c> is not mistaken for a link target.
    /// </summary>
    private static Match? LinkWhoseTargetIs(MatchCollection links, Group group)
        => links.FirstOrDefault(m => m.Index + m.Length == group.End
                                     && m.Groups["target"].Index == group.ContentStart);

    /// <summary>
    /// A11. Widens a removal over the bidi controls it would orphan, and only those. Called from <c>Cut</c>
    /// in <see cref="StripLine"/>, so every removal path gets it except the declared unlink opt-out.
    ///
    /// <para>A control goes only when the removal leaves it bounding no surviving text: an implicit mark
    /// touching the span, a paired control whose partner the removal takes, or a terminator that closes
    /// nothing on the line (inert by the Unicode algorithm). Invariant: no surviving character changes
    /// embedding level. Do not widen it to "every adjacent control": at the PDF+LRE seam between two
    /// adjacent runs (<c>LRE abc PDF LRE (EXCERPT) PDF</c>) that takes <c>abc</c>'s PDF and leaves its LRE
    /// open over the rest of the line.</para>
    ///
    /// <para>Not decided here: an unmatched initiator the text already carried stays (this removal did not
    /// make it, DECISION 3's argument); pairing is per class, so a mixed <c>LRI ... LRE ... PDI</c> nest
    /// keeps its control; an implicit mark may still act on a surviving neutral on its far side.</para>
    /// </summary>
    private static (int Start, int End) ExpandOverOrphanedBidiMarks(string line, int start, int end)
    {
        // Each pass may uncover a control the last one hid, so this runs to a fixpoint: LRE LRM (EXCERPT)
        // LRM PDF needs the marks taken before the pair can see that it hugs the span.
        while (true)
        {
            var moved = false;

            while (start > 0 && IsImplicitMark(line[start - 1])) { start--; moved = true; }
            while (end < line.Length && IsImplicitMark(line[end])) { end++; moved = true; }

            // A PAIR THAT HUGS THE SPAN closes over nothing once the span is gone (`LRE(EXCERPT)PDF`).
            // Both halves go together, which keeps the level of everything outside them exactly as it was.
            if (start > 0 && end < line.Length && IsInitiator(line[start - 1])
                && MatchingTerminatorOf(line, start - 1) == end)
            {
                start--;
                end++;
                moved = true;
                continue;
            }

            if (start > 0 && IsOrphanedBy(line, start - 1, start, end)) { start--; moved = true; }
            if (end < line.Length && IsOrphanedBy(line, end, start, end)) { end++; moved = true; }

            if (!moved) return (start, end);
        }
    }

    /// <summary>
    /// Whether removing <c>[start, end)</c> leaves the control at <paramref name="at"/> with nothing to
    /// bound: its partner is inside the span, or - for a terminator only - there is no partner anywhere on
    /// the line, which by the Unicode algorithm makes it a character that does nothing.
    /// </summary>
    private static bool IsOrphanedBy(string line, int at, int start, int end)
    {
        var c = line[at];

        if (IsInitiator(c))
        {
            var terminator = MatchingTerminatorOf(line, at);
            return terminator >= start && terminator < end;
        }

        if (IsTerminator(c))
        {
            var initiator = MatchingInitiatorOf(line, at);
            return initiator < 0 || (initiator >= start && initiator < end);
        }

        return false;
    }

    /// <summary>
    /// The index of the terminator that closes the initiator at <paramref name="at"/>, or -1. Counts depth
    /// over that initiator's OWN class only, because a PDF does not close an isolate and a PDI does not
    /// close an embedding.
    /// </summary>
    private static int MatchingTerminatorOf(string line, int at)
    {
        var terminator = TerminatorFor(line[at]);
        var depth = 0;

        for (var i = at; i < line.Length; i++)
        {
            if (OpensWhat(line[i], terminator)) depth++;
            else if (line[i] == terminator && --depth == 0) return i;
        }

        return -1;
    }

    /// <summary>The mirror of <see cref="MatchingTerminatorOf"/>: the initiator this terminator closes, or -1.</summary>
    private static int MatchingInitiatorOf(string line, int at)
    {
        var terminator = line[at];
        var depth = 0;

        for (var i = at; i >= 0; i--)
        {
            if (line[i] == terminator) depth++;
            else if (OpensWhat(line[i], terminator) && --depth == 0) return i;
        }

        return -1;
    }

    /// <summary>
    /// DECISION 5. A removal takes the delimiters it emptied, or the whitespace it stranded against one.
    /// The bidi rule is deliberately NOT here: this is the markdown half, it is the only half the
    /// whole-group path wants on its own terms (balanced pairs only, see <see cref="StripLine"/>), and
    /// A11 belongs to every removal rather than to the ones that happen to call this.
    /// </summary>
    private static (int Start, int End) ExpandOverWrapperDelimiters(string line, int start, int end)
    {
        var left = start;
        while (left > 0 && WrapperChars.IndexOf(line[left - 1]) >= 0) left--;

        var right = end;
        while (right < line.Length && WrapperChars.IndexOf(line[right]) >= 0) right++;

        // The wrapper held nothing but this token, so it goes too: `*chapter-text:0*` would otherwise
        // leave `**`, which opens an emphasis run that never closes.
        if (left < start && right > end && start - left == right - end && line[left] == line[right - 1])
            return (left, right);

        // The wrapper still holds words. Take the whitespace the removal stranded against the delimiter,
        // because in CommonMark a space-preceded closer never closes and `**see **` would render the rest
        // of the paragraph bold.
        if (right > end && left == start)
        {
            var s = start;
            while (s > 0 && (line[s - 1] == ' ' || line[s - 1] == '\t')) s--;
            return (s, end);
        }

        if (left < start && right == end)
        {
            var e = end;
            while (e < line.Length && (line[e] == ' ' || line[e] == '\t')) e++;
            return (start, e);
        }

        return (start, end);
    }

    /// <summary>Words left in a parenthetical once its internal tokens are taken out of it.</summary>
    private static int ResidueOf(string line, Group group, IEnumerable<(int Start, int End)> inside)
    {
        var content = line[group.ContentStart..group.ContentEnd].ToCharArray();

        foreach (var (start, end) in inside)
            for (var i = start; i < end; i++)
                content[i - group.ContentStart] = ' ';

        return ResidueWord.Matches(new string(content)).Count;
    }

    private static string Apply(string line, List<(int Start, int End)> removals, int prefixLength)
    {
        // Expansion can make two removals touch or overlap, and splicing those independently would eat
        // text between them, so they are merged first.
        var merged = new List<(int Start, int End)>();

        foreach (var span in removals.OrderBy(r => r.Start).ThenBy(r => r.End))
        {
            if (merged.Count > 0 && span.Start <= merged[^1].End)
                merged[^1] = (merged[^1].Start, Math.Max(merged[^1].End, span.End));
            else
                merged.Add(span);
        }

        // Right to left, so every span still indexes the text it was measured against.
        for (var i = merged.Count - 1; i >= 0; i--)
            line = JoinAtSeam(line[..merged[i].Start], line[merged[i].End..], prefixLength);

        return line;
    }

    /// <summary>
    /// The punctuation a removal strands, repaired AT THE SEAM THE REMOVAL MADE and nowhere else.
    /// Whitespace and punctuation the model wrote elsewhere on the line is unreachable from here, not
    /// merely left alone: a line-wide repair reaches text the strip never touched.
    /// </summary>
    private static string JoinAtSeam(string left, string right, int prefixLength)
    {
        // A list marker's own spacing is not whitespace a removal created, so the scan stops at it.
        var l = left.Length;
        while (l > prefixLength && (left[l - 1] == ' ' || left[l - 1] == '\t')) l--;

        var r = 0;
        while (r < right.Length && (right[r] == ' ' || right[r] == '\t')) r++;

        var head = left[..l];
        var tail = right[r..];
        var spaced = left.Length > l || r > 0;
        var before = l > 0 ? left[l - 1] : '\0';

        if (before == '(' || before == '[')
        {
            // The opener the removal left holding nothing, with or without the separator that introduced
            // what went: "(מצא פתיחה: finding:x)" would otherwise close as "(מצא פתיחה:)" or "()".
            var rest = tail;
            if (rest.Length > 0 && (rest[0] == ',' || rest[0] == ';' || rest[0] == ':'))
                rest = rest[1..].TrimStart(' ', '\t');

            if (rest.Length > 0 && rest[0] == (before == '(' ? ')' : ']'))
                return head[..^1] + rest[1..];

            return head + tail;
        }

        // A separator now leaning on a closer, and a closer or a sentence ending now leaning on the space
        // the removal left in front of it.
        if ((before == ',' || before == ';' || before == ':') && tail.Length > 0
            && (tail[0] == ')' || tail[0] == ']'))
            return head[..^1] + tail;

        if (tail.Length > 0 && SeamPunctuation.Contains(tail[0]))
            return head + tail;

        if (!spaced) return head + tail;

        // Two runs of whitespace that met when the text between them went.
        var gap = head.Length > 0 && (head[^1] == ' ' || head[^1] == '\t') ? string.Empty : " ";
        return head + gap + tail;
    }

    /// <summary>
    /// An internal token, and whether it is one that only counts INSIDE a bracket group. A label fragment
    /// is <c>GroupOnly</c>: <c>excerpt</c> and <c>whole chapter</c> are words the grounding clause tells
    /// the model to reason with, so they are only ever a leak as the whole content of a gloss, and they go
    /// only when that whole gloss goes.
    /// </summary>
    private readonly record struct Token(int Start, int End, bool GroupOnly);

    /// <summary>
    /// Every internal token on the line, de-overlapped and in document order. A LABEL FRAGMENT counts only
    /// inside a group (DECISION 4); everything else carries a shape no sentence produces and counts
    /// wherever it stands, including inside a bare inline code span (A14, the type's code-span policy). A
    /// fenced block never reaches this method: <see cref="Strip(string?, out int)"/> skips it line by line.
    /// </summary>
    private static List<Token> Tokens(string line, List<Group> groups, MatchCollection links)
    {
        var spans = new List<Token>();

        foreach (Match m in BracketedLabel.Matches(line))
        {
            // DECISION 5: a square pair that is a markdown link's TEXT is the half a reader sees, not a
            // label. `[chapter 1](chapter-text:0)` must not lose the words "chapter 1".
            if (links.Any(l => l.Index == m.Index)) continue;
            spans.Add(new Token(m.Index, m.Index + m.Length, false));
        }

        foreach (Match m in SlugCandidate.Matches(line))
            if (BookArtifactRefs.LooksLikeArtifactRef(m.Value))
                spans.Add(new Token(m.Index, m.Index + m.Length, false));

        foreach (Match m in BareBookBrief.Matches(line))
            spans.Add(new Token(m.Index, m.Index + m.Length, false));

        foreach (var group in groups)
        {
            // A GLOSS IS A PARENTHETICAL (DECISION 2 and DECISION 4): label fragments count only inside a
            // ROUND pair. A square pair in prose is the author's own aside, so `He gave me [an excerpt] of
            // it.` keeps its words. Slugs and `[CHAPTER n]` labels are minted above, outside this loop, and
            // count in any pair.
            if (line[group.Start] != '(') continue;

            foreach (var fragment in LabelFragments)
                foreach (var at in Occurrences(line, fragment, group.ContentStart, group.ContentEnd))
                    spans.Add(new Token(at, at + fragment.Length, true));
        }

        return Deoverlap(spans);
    }

    private static IEnumerable<int> Occurrences(string line, string needle, int from, int to)
    {
        var at = from;

        while (at < to)
        {
            var found = line.IndexOf(needle, at, to - at, StringComparison.OrdinalIgnoreCase);
            if (found < 0) yield break;

            var beforeOk = found == 0 || !char.IsLetterOrDigit(line[found - 1]);
            var after = found + needle.Length;
            var afterOk = after >= line.Length || !char.IsLetterOrDigit(line[after]);
            if (beforeOk && afterOk) yield return found;

            at = found + needle.Length;
        }
    }

    /// <summary>Longest-first, so <c>[CHAPTER 0 EXCERPT]</c> is one token and not a label plus a fragment.</summary>
    private static List<Token> Deoverlap(List<Token> spans)
    {
        var kept = new List<Token>();

        foreach (var span in spans.OrderBy(s => s.Start).ThenByDescending(s => s.End - s.Start))
            if (kept.All(k => span.Start >= k.End || span.End <= k.Start))
                kept.Add(span);

        return kept.OrderBy(s => s.Start).ToList();
    }

    private readonly record struct Group(int Start, int End, int ContentStart, int ContentEnd);

    /// <summary>
    /// The round and square bracket pairs on the line, non-nested (first closer wins) and never crossing a
    /// newline. A square pair that is itself a bracketed label is NOT a group - it is a token - so a
    /// <c>[CHAPTER 7]</c> is removed as one thing rather than analysed for residue.
    ///
    /// <para>A link's text is deliberately not exempted here: DECISION 5's protection of it lives in
    /// <see cref="Tokens"/>, which keeps label fragments out of square pairs. An exemption here too would
    /// make a link whose text IS a slug (<c>[chapter-text:0](https://x)</c>) keep empty brackets instead of
    /// losing the pair.</para>
    /// </summary>
    private static List<Group> Groups(string line, MatchCollection links)
    {
        var groups = new List<Group>();
        var labels = BracketedLabel.Matches(line)
            .Where(m => !links.Any(l => l.Index == m.Index))
            .Select(m => m.Index)
            .ToHashSet();

        for (var i = 0; i < line.Length; i++)
        {
            var open = line[i];
            if (open != '(' && open != '[') continue;
            if (open == '[' && labels.Contains(i)) continue;

            var close = line.IndexOf(open == '(' ? ')' : ']', i + 1);
            if (close < 0) continue;

            groups.Add(new Group(i, close + 1, i + 1, close));
            i = close;
        }

        return groups;
    }

    /// <summary>What a removal must not leave a space in front of. Used only at a seam, never on a line.</summary>
    private static readonly char[] SeamPunctuation = { '.', ',', ';', ':', '!', '?', ')', ']' };

    /// <summary>
    /// A list marker and its indentation, kept out of the tidying so a bullet's own <c>"*   "</c> spacing
    /// survives a strip somewhere later on the same line.
    /// </summary>
    private static readonly Regex ListPrefix = new(
        @"^[ \t]*(?:[-*+]|\d+[.)])?[ \t]*", RegexOptions.CultureInvariant);

    /// <summary>
    /// What is left over once every seam has been joined: a removal that took the head of the line, and a
    /// removal that took its tail. The punctuation repair lives at the seam (<see cref="JoinAtSeam"/>), so
    /// nothing here reaches text the strip did not touch, and nothing puts a bracket back (DECISION 3).
    ///
    /// <para>A markdown HARD LINE BREAK the model wrote (two trailing spaces, rendered as
    /// <c>&lt;br&gt;</c>) is read off <c>text</c> before the trim and reattached after. A plain
    /// <c>TrimEnd()</c> would merge two lines into one paragraph, and only on lines where a token leaked.</para>
    /// </summary>
    private static string Tidy(string text, string prefix)
    {
        // Anything white BEYOND the line's original marker is whitespace a removal created.
        var line = (text.StartsWith(prefix, StringComparison.Ordinal) ? text[prefix.Length..] : text)
            .TrimStart(' ', '\t');

        var hardBreak = line.Length >= 2 && line[^1] == ' ' && line[^2] == ' ';
        var trimmed = (prefix + line).TrimEnd();

        return hardBreak && trimmed.Length > 0 ? trimmed + "  " : trimmed;
    }
}
