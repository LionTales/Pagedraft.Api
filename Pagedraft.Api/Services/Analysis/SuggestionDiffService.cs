using System;
using System.Collections.Generic;
using System.Linq;
using DiffPlex;
using Microsoft.Extensions.Options;
using Pagedraft.Api.Models;
using Pagedraft.Api.Services.Ai.Contracts;
using Pagedraft.Api.Services;
using Pagedraft.Api.Services.Analysis.Hebrew;

namespace Pagedraft.Api.Services.Analysis;

/// <summary>
/// One proofread suggestion the orthographic-impossibility safety net withheld, kept so the drop is
/// OBSERVABLE rather than silent. A fail-safe whose drops are invisible ships failures invisibly.
/// </summary>
/// <param name="OriginalText">The manuscript span the withheld suggestion would have replaced.</param>
/// <param name="SuggestedText">The replacement that was withheld.</param>
/// <param name="OffendingWord">
/// The mechanically impossible word the replacement introduced - a Hebrew final form in a non-final
/// position. This is the whole reason the suggestion was dropped, so it goes in the log line verbatim.
/// </param>
public readonly record struct DroppedImpossibleSuggestion(
    string OriginalText, string SuggestedText, string OffendingWord);

/// <summary>
/// What <see cref="SuggestionDiffService.ComputeProofreadSuggestions(string, string, out ProofreadShapeGuardOutcome)"/>
/// withheld on one call. An empty <see cref="Dropped"/> is the success shape, not a missing measurement;
/// <see cref="Ran"/> tells "ran and found nothing" from "switched off". That distinction is in-process only:
/// <c>AnalysisRunLog.SuppressedSuggestionCount</c> stores the count alone, so the two read the same there.
/// "Withheld" is measured against what the caller receives: a call that trips the suggestion cap returns
/// nothing and reports zero drops.
/// </summary>
/// <param name="Ran">False when <c>Ai:HebrewStyle:DropOrthographicallyImpossibleSuggestions</c> is off.</param>
/// <param name="DroppedOrNull">Backing storage for <see cref="Dropped"/>, null on
/// <c>default(ProofreadShapeGuardOutcome)</c>; read <see cref="Dropped"/>, never this.</param>
public readonly record struct ProofreadShapeGuardOutcome(
    bool Ran, IReadOnlyList<DroppedImpossibleSuggestion>? DroppedOrNull)
{
    /// <summary>
    /// The withheld suggestions, in the order the diff produced them. Never null, even on
    /// <c>default(ProofreadShapeGuardOutcome)</c>, so callers can foreach it unconditionally.
    /// </summary>
    public IReadOnlyList<DroppedImpossibleSuggestion> Dropped =>
        DroppedOrNull ?? Array.Empty<DroppedImpossibleSuggestion>();

    /// <summary>How many suggestions the guard withheld. Zero when it did not run.</summary>
    public int DroppedCount => Dropped.Count;

    /// <summary>The outcome of a run on which the guard was switched off.</summary>
    public static ProofreadShapeGuardOutcome NotRun { get; } =
        new(false, Array.Empty<DroppedImpossibleSuggestion>());
}

/// <summary>
/// Computes proofread and line-edit suggestions on the server: the canonical producer of proofread
/// suggestions. The frontend proofread-diff.ts is a fallback used only when a result carries no server
/// suggestions, and it is not a mirror (diff-match-patch with semantic cleanup there, a raw DiffPlex
/// character diff that aligns its own spans here), so a change on one side is not reflected on the other.
///
/// Correctness contract: the editor applies suggestions one at a time by offset, so every suggestion must
/// be exactly the correction the diff implies for its own span. Split ranges are verified against resultText
/// (SubRangesReproduceResult) and fall back to the whole range; whole merged ranges map exactly
/// (BuildMergedWordRanges' BOUNDARY INVARIANT). A change to span construction keeps both. The contract is
/// per suggestion, not "the set rebuilds resultText": the filters may drop a correction (a whitespace-only
/// span artifact, an insertion that expands to zero width at a string edge), which leaves the original text.
/// </summary>
public class SuggestionDiffService
{
    /// <summary>
    /// Whether the orthographic-impossibility safety net runs, read once per instance from
    /// <c>Ai:HebrewStyle:DropOrthographicallyImpossibleSuggestions</c> (default true). It lives here, not at the
    /// AttachSuggestions seam, because the gold harness (<c>ProofreadQualityTests</c>) and the real-prose harness
    /// (<c>RealProsePrecisionLiveTests</c>) call <see cref="ComputeProofreadSuggestions(string, string)"/> directly
    /// and would never see it there. Those harnesses construct the service with the guard off, since they measure
    /// what the model proposed (pinned by <c>MeasurementHarnessGuardPostureTests</c>); production and the class
    /// default run with it on.
    /// </summary>
    private readonly bool _dropImpossibleShapes;

    /// <summary>
    /// Parameterless construction (tests, and any caller with no configuration in scope) takes the
    /// CLASS defaults of <see cref="HebrewStyleOptions"/>, i.e. the same posture production ships.
    /// </summary>
    public SuggestionDiffService() : this(new HebrewStyleOptions())
    {
    }

    /// <summary>DI construction. Binds <c>Ai:HebrewStyle</c>.</summary>
    public SuggestionDiffService(IOptions<HebrewStyleOptions> options)
        : this(options?.Value ?? new HebrewStyleOptions())
    {
    }

    /// <summary>
    /// Test-friendly construction: pass options directly without IOptions wrapping. Internal, not
    /// public: a second public one-parameter constructor beside <see cref="SuggestionDiffService(IOptions{HebrewStyleOptions})"/>
    /// would make container resolution ambiguous the moment <see cref="HebrewStyleOptions"/> is ever
    /// registered as a bare service, and that failure would surface at startup, not at build.
    /// </summary>
    internal SuggestionDiffService(HebrewStyleOptions options)
    {
        _dropImpossibleShapes =
            (options ?? new HebrewStyleOptions()).DropOrthographicallyImpossibleSuggestions;
    }

    private const int MaxSuggestionCountForProofread = 2_000;
    private const int MergeGapThreshold = 1;
    // Target one-word-level proofread suggestions; larger rewrites belong in Line Edit.
    private const int MaxWordsPerSuggestion = 1;

    // Near-match anchoring bounds (see FindUniqueNearMatch). A genuine morphological mis-quote (the only
    // case the near-match recovers) is a 1-2 edit slip on a single word, so we hard-cap the absolute edit
    // budget rather than let the percentage threshold grant 5-10 edits on a long span - a budget that wide
    // lets a span quoted from PRECEDING/FOLLOWING context (still injected at Scene scope) drift onto a
    // merely prose-similar body window. The span must ALSO share a verbatim multi-word run covering at
    // least MinWordRunFractionOfSpan of its length, so a span that overlaps the body only in a short
    // stopword run ("the old", "ושמענו את") is dropped, not fuzzily anchored.
    private const int MaxNearMatchEditDistance = 4;
    private const double MinWordRunFractionOfSpan = 0.25;

    /// <summary>
    /// Proofread suggestions from a DiffPlex character diff of the original against the proofread result;
    /// offsets are in the normalized original and mapped back when highlights are applied. Steps 1-2 expand
    /// each diff block to word boundaries and merge; step 3 splits oversized ranges; steps 4-5 map each range
    /// to the result, one suggestion per word; step 6 withholds any suggestion that introduces a mechanically
    /// impossible Hebrew word (<see cref="HebrewOrthographyShapeGuard"/>) unless the guard is off. This overload
    /// discards what step 6 withheld, correct only where nothing observes the drop; else use the three-argument one.
    /// </summary>
    public List<AnalysisSuggestion> ComputeProofreadSuggestions(string originalText, string resultText) =>
        ComputeProofreadSuggestions(originalText, resultText, out _);

    /// <summary>
    /// <see cref="ComputeProofreadSuggestions(string, string)"/>, additionally reporting what the
    /// orthographic-impossibility safety net withheld so the drop can be logged and counted rather than
    /// vanishing. See <see cref="ProofreadShapeGuardOutcome"/>.
    /// </summary>
    public List<AnalysisSuggestion> ComputeProofreadSuggestions(
        string originalText, string resultText, out ProofreadShapeGuardOutcome guardOutcome)
    {
        // The outcome of a call that withholds nothing: it still reports whether the guard is ENABLED
        // (a fact about configuration, true on every return path of this method) beside a zero drop
        // count. Every early return below reports this shape, and so does the suggestion cap.
        var withheldNothing = _dropImpossibleShapes
            ? new ProofreadShapeGuardOutcome(true, Array.Empty<DroppedImpossibleSuggestion>())
            : ProofreadShapeGuardOutcome.NotRun;

        guardOutcome = withheldNothing;

        if (string.IsNullOrWhiteSpace(originalText) || string.IsNullOrWhiteSpace(resultText))
            return new List<AnalysisSuggestion>();

        var normOrig = TextNormalization.NormalizeTextForAnalysis(originalText);
        var normResult = TextNormalization.NormalizeTextForAnalysis(resultText);

        var differ = new Differ();
        var diff = differ.CreateCharacterDiffs(normOrig, normResult, ignoreCase: false, ignoreWhitespace: false);

        if (diff.DiffBlocks.Count == 0)
            return new List<AnalysisSuggestion>();

        // Steps 1-2: expand each diff block to word boundaries, then merge overlapping/adjacent ranges.
        var merged = BuildMergedWordRanges(normOrig, diff.DiffBlocks);

        if (merged.Count == 0)
            return new List<AnalysisSuggestion>();

        // Step 3: split any oversized merged range back into individual diff-block-aligned sub-ranges.
        var ranges = SplitOversizedRanges(merged, diff.DiffBlocks, normOrig, normResult);

        // Step 4: build cumulative delta via diff blocks to map original positions to result positions.
        var blocks = diff.DiffBlocks;

        // Step 5: map each merged original word range to the result and build suggestions.
        var suggestions = new List<AnalysisSuggestion>();
        foreach (var (wStart, wEnd, isWholeRange) in ranges)
        {
            var origWord = normOrig[wStart..wEnd];

            var rStart = OrigToResultPos(wStart, blocks);
            var rEnd = OrigToResultPos(wEnd, blocks, includeInsertionAtPos: true);

            rStart = Math.Max(0, Math.Min(rStart, normResult.Length));
            rEnd = Math.Max(rStart, Math.Min(rEnd, normResult.Length));

            var sugWord = rStart < rEnd ? normResult[rStart..rEnd] : string.Empty;

            if (string.Equals(origWord, sugWord, StringComparison.Ordinal))
                continue;

            // Shrink the span to its minimal differing core by dropping whole words common to both
            // sides. A character diff can fuse an unchanged neighbour into the range - deleting a
            // sentence yields "Second ... removed. Third" -> "Third" - which is correct but unreadable
            // as a suggestion. Cuts are made only at a word boundary on BOTH sides, so a word-join
            // correction ("ל הראות" -> "להראות") is never reduced to a cryptic "ל " -> "ל".
            var (trimStart, trimEnd, trimmedSug) = TrimCommonWholeWordAffixes(normOrig, wStart, wEnd, sugWord);
            // Backstop, unreachable by construction: the trim's NON-DEGENERACY back-off guarantees a
            // non-empty original span. Kept - and written as >= rather than the narrower "empty span AND
            // empty suggestion" - because a zero-width span fails SILENTLY in the client (empty needle =>
            // stale => Apply is a no-op), so it must never escape even if the trim is changed later.
            if (trimStart >= trimEnd)
                continue;

            var spanStart = trimStart;
            var spanEnd = trimEnd;
            origWord = normOrig[spanStart..spanEnd];
            sugWord = trimmedSug;

            var origLen = spanEnd - spanStart;
            var sugLen = sugWord.Length;

            // Reject pathological suggestions where a large original maps to an empty or tiny replacement.
            // They guard against a misaligned mapping, possible only on a split range (BuildMergedWordRanges'
            // BOUNDARY INVARIANT); on a whole range they would suppress legitimate large deletions.
            if (!isWholeRange)
            {
                if (origLen > 40 && sugLen <= 8) continue;
                if (origLen > 25 && sugLen == 0) continue;
            }

            // Reject suggestions where result mapping is disproportionately large
            // (typically from diff misalignment caused by AI hallucination / repetition loops)
            if (sugLen > origLen * 5 + 30) continue;

            suggestions.Add(new AnalysisSuggestion
            {
                StartOffset = spanStart,
                EndOffset = spanEnd,
                OriginalText = origWord,
                SuggestedText = sugWord,
                Reason = "Proofread",
                ContextBefore = normOrig[Math.Max(0, spanStart - 50)..spanStart],
                ContextAfter = normOrig[spanEnd..Math.Min(normOrig.Length, spanEnd + 50)]
            });
        }

        suggestions = suggestions.Where(IsMeaningfulSuggestion).ToList();

        // Step 6: the orthographic-impossibility safety net. It runs LAST, over the finished suggestion
        // list, so it can only ever REMOVE entries - the guarded list is always a subsequence of the
        // unguarded one, which is the bound that makes it safe to enable by default (pinned by
        // HebrewOrthographyShapeGuardTests.GuardedOutput_IsAlwaysASubsequenceOfUnguardedOutput).
        if (_dropImpossibleShapes)
            suggestions = ApplyShapeGuard(suggestions, out guardOutcome);

        if (suggestions.Count > MaxSuggestionCountForProofread)
        {
            // DECISION: the cap discards the ENTIRE result, so the guard withheld nothing FROM THE USER
            // here and the honest report is zero drops - reported as "ran, dropped nothing" rather than
            // NotRun, because NotRun means the kill switch is off and the switch's state is unchanged.
            guardOutcome = withheldNothing;
            return new List<AnalysisSuggestion>();
        }

        return suggestions;
    }

    /// <summary>
    /// Partition <paramref name="suggestions"/> into the ones that survive the orthographic-impossibility
    /// safety net and the ones it withholds. Pure: it neither mutates nor reorders the survivors, and it
    /// never alters a suggestion's text or offsets.
    ///
    /// The withheld entries are RETURNED, not swallowed. The caller is expected to log and count them;
    /// a drop nobody can see is the failure mode this signature exists to prevent.
    /// </summary>
    private static List<AnalysisSuggestion> ApplyShapeGuard(
        List<AnalysisSuggestion> suggestions, out ProofreadShapeGuardOutcome guardOutcome)
    {
        List<DroppedImpossibleSuggestion>? dropped = null;
        var kept = new List<AnalysisSuggestion>(suggestions.Count);

        foreach (var s in suggestions)
        {
            if (HebrewOrthographyShapeGuard.WouldDrop(s.OriginalText, s.SuggestedText, out var offender))
            {
                dropped ??= new List<DroppedImpossibleSuggestion>();
                dropped.Add(new DroppedImpossibleSuggestion(
                    s.OriginalText ?? string.Empty, s.SuggestedText ?? string.Empty, offender));
                continue;
            }

            kept.Add(s);
        }

        guardOutcome = new ProofreadShapeGuardOutcome(
            true,
            (IReadOnlyList<DroppedImpossibleSuggestion>?)dropped
                ?? Array.Empty<DroppedImpossibleSuggestion>());

        return dropped is null ? suggestions : kept;
    }

    /// <summary>
    /// Steps 1-2 of <see cref="ComputeProofreadSuggestions"/>: expand every diff block's original range
    /// outward to whole-word boundaries, then sort and merge ranges that overlap or sit within
    /// <see cref="MergeGapThreshold"/> of each other.
    /// BOUNDARY INVARIANT: no boundary of a returned range falls strictly inside a block's deleted range, so
    /// <see cref="OrigToResultPos"/> maps it exactly and a whole merged range needs no verification. It holds
    /// because expansion only widens, every block that deletes contributes a range covering it, and a merge
    /// group spans its members' min to max. Only splitting can put a boundary inside a block, which is why
    /// <see cref="SubRangesReproduceResult"/> checks splits and the pathological guards stay on for them.
    /// Enforced by SuggestionDiffServiceTests.MergedRangeBoundaries_NeverFallInsideADiffBlock; `internal` for it.
    /// </summary>
    internal static List<(int Start, int End)> BuildMergedWordRanges(
        string normOrig, IList<DiffPlex.Model.DiffBlock> diffBlocks)
    {
        // Step 1: expand each diff block to word boundaries in the original text.
        var wordRanges = new List<(int Start, int End)>();
        foreach (var block in diffBlocks)
        {
            if (block.DeleteCountA == 0 && block.InsertCountB == 0)
                continue;

            // NOTE: SnapToWordBoundaries does the same expansion for the consistency near-match path - duplication is intentional; consolidate deliberately when refactoring.
            var (s, e) = ExpandToAnchorableSpan(normOrig, block.DeleteStartA, block.DeleteStartA + block.DeleteCountA);

            if (s < e)
                wordRanges.Add((s, e));
        }

        if (wordRanges.Count == 0)
            return new List<(int Start, int End)>();

        // Step 2: sort and merge overlapping/adjacent word ranges.
        wordRanges.Sort((a, b) => a.Start != b.Start ? a.Start.CompareTo(b.Start) : a.End.CompareTo(b.End));
        var merged = new List<(int Start, int End)> { wordRanges[0] };
        for (var i = 1; i < wordRanges.Count; i++)
        {
            var current = wordRanges[i];
            var last = merged[^1];
            if (current.Start <= last.End + MergeGapThreshold)
                merged[^1] = (last.Start, Math.Max(last.End, current.End));
            else
                merged.Add(current);
        }

        return merged;
    }

    /// <summary>
    /// Maps a position in the normalized original to the result text, applying every diff block whose deleted
    /// range ends before or at it. Exact for a merged range's boundaries, which never fall inside a deleted range
    /// (<see cref="BuildMergedWordRanges"/>). The interpolation branch serves split sub-range boundaries and is
    /// approximate, which is why <see cref="SubRangesReproduceResult"/> verifies every split. `internal` for
    /// SuggestionDiffServiceTests.MergedRangeBoundaries_NeverFallInsideADiffBlock, which pins the exactness.
    /// </summary>
    internal static int OrigToResultPos(int origPos, IList<DiffPlex.Model.DiffBlock> blocks, bool includeInsertionAtPos = false)
    {
        var delta = 0;
        foreach (var block in blocks)
        {
            var deleteEnd = block.DeleteStartA + block.DeleteCountA;

            if (deleteEnd < origPos)
            {
                delta += block.InsertCountB - block.DeleteCountA;
            }
            else if (includeInsertionAtPos && block.DeleteCountA == 0 && block.DeleteStartA == origPos)
            {
                // A PURE INSERTION sitting exactly on this position. Whether it belongs to the span
                // ending here or the span starting here is ambiguous by offset alone, so the caller
                // decides: span ENDS pass true and absorb it, span STARTS pass false and skip it (so
                // the insertion is never counted twice). Without it, added sentence-final punctuation is
                // lost: "ארוך" maps to "ארוך", compares equal, and the correction is dropped.
                delta += block.InsertCountB;
            }
            else if (block.DeleteStartA < origPos)
            {
                // origPos is inside a deleted range. This can happen when we later split
                // merged ranges by words. Approximate the mapping by interpolating within
                // the inserted span, so multiple split points inside the same deleted range
                // don't all collapse to the exact same result position.
                if (block.DeleteCountA <= 0)
                {
                    return block.InsertStartB;
                }

                var clamped = Math.Max(block.DeleteStartA, Math.Min(origPos, deleteEnd));
                var rel = (double)(clamped - block.DeleteStartA) / block.DeleteCountA;
                var mappedWithin = (int)Math.Round(rel * block.InsertCountB);
                return block.InsertStartB + mappedWithin;
            }
            else
            {
                break;
            }
        }
        return origPos + delta;
    }

    /// <summary>
    /// Splits a merged range of more than <see cref="MaxWordsPerSuggestion"/> words back into diff-block-aligned
    /// sub-ranges, so nearby character edits do not fuse into one large suggestion. DiffPlex's minimal character
    /// diff need not align on words: "היא היא ידעה" → "היא ידעה" would split into "היא"→"י" plus "ידעה"→"דעה".
    /// The editor applies suggestions one at a time, so such a split corrupts the document; every split is
    /// verified against the result text and falls back to the whole range when it fails.
    /// </summary>
    private static List<(int Start, int End, bool WholeRange)> SplitOversizedRanges(
        List<(int Start, int End)> merged,
        IList<DiffPlex.Model.DiffBlock> diffBlocks,
        string normOrig,
        string normResult)
    {
        var result = new List<(int Start, int End, bool WholeRange)>(merged.Count);
        foreach (var (mStart, mEnd) in merged)
        {
            if (CountWords(normOrig, mStart, mEnd) <= MaxWordsPerSuggestion)
            {
                result.Add((mStart, mEnd, true));
                continue;
            }

            // A range can read as multiple ORIGINAL words only because a space between them was
            // DELETED (e.g. "ל הראות" → "להראות"): the correction joins two words into one. Splitting
            // such a range into per-word sub-ranges destroys the edit - each half then maps to an
            // unchanged word and the join is lost. If every diff block touching this range deletes (or
            // inserts) only whitespace, the multi-word count is an artifact of the join; keep the range
            // whole so the join surfaces as one suggestion.
            if (IsWhitespaceOnlyEdit(diffBlocks, normOrig, mStart, mEnd))
            {
                result.Add((mStart, mEnd, true));
                continue;
            }

            // Re-expand each diff block within this merged range into its own word-boundary range
            var subRanges = new List<(int Start, int End)>();
            foreach (var block in diffBlocks)
            {
                if (block.DeleteCountA == 0 && block.InsertCountB == 0)
                    continue;
                if (block.DeleteStartA + block.DeleteCountA <= mStart || block.DeleteStartA >= mEnd) continue;

                var (s, e) = ExpandToAnchorableSpan(normOrig, block.DeleteStartA, block.DeleteStartA + block.DeleteCountA);
                if (s < e)
                    subRanges.Add((s, e));
            }

            if (subRanges.Count == 0)
            {
                result.Add((mStart, mEnd, true));
                continue;
            }

            // Merge only truly overlapping sub-ranges (no gap tolerance)
            subRanges.Sort((a, b) => a.Start != b.Start ? a.Start.CompareTo(b.Start) : a.End.CompareTo(b.End));
            var subMerged = new List<(int Start, int End)> { subRanges[0] };
            for (var i = 1; i < subRanges.Count; i++)
            {
                var cur = subRanges[i];
                var prev = subMerged[^1];
                if (cur.Start < prev.End) // strict overlap only
                    subMerged[^1] = (prev.Start, Math.Max(prev.End, cur.End));
                else
                    subMerged.Add(cur);
            }

            // Finally, enforce MaxWordsPerSuggestion by splitting any remaining
            // multi-word ranges into per-word segments.
            var candidate = new List<(int Start, int End)>();
            foreach (var (s, e) in subMerged)
            {
                if (CountWords(normOrig, s, e) <= MaxWordsPerSuggestion)
                {
                    candidate.Add((s, e));
                }
                else
                {
                    candidate.AddRange(SplitRangeByWords(normOrig, s, e, MaxWordsPerSuggestion));
                }
            }

            // Only accept the split if the per-word sub-ranges still reproduce the corrected text.
            // Otherwise the character diff did not align to word boundaries here, and splitting
            // would emit individually-corrupting suggestions - keep the range whole instead.
            if (candidate.Count > 0 && SubRangesReproduceResult(normOrig, normResult, diffBlocks, mStart, mEnd, candidate))
                result.AddRange(candidate.Select(r => (r.Start, r.End, WholeRange: false)));
            else
                result.Add((mStart, mEnd, true));
        }
        return result;
    }

    /// <summary>
    /// Expand a diff block's original range [start, end) outward to whole-word boundaries so the
    /// suggestion covers readable, anchorable text rather than a bare character slice.
    ///
    /// A pure insertion (DeleteCountA == 0) arrives zero-width. Usually it sits against a word and
    /// the word expansion grows it. When BOTH neighbours are non-word characters it cannot grow -
    /// e.g. the third dot appended to "בשמונה.." lands between a '.' and a space - and a zero-width
    /// range is discarded by the caller, so the correction silently never reaches the user even
    /// though resultText contains it. In that case widen to the surrounding non-whitespace token,
    /// which yields "בשמונה.." -> "בשמונה..." instead of nothing at all.
    /// </summary>
    private static (int Start, int End) ExpandToAnchorableSpan(string normOrig, int start, int end)
    {
        var s = start;
        var e = end;

        // Absorb a partially-covered whitespace RUN first. Collapsing "מן   הים" to "מן הים" deletes
        // only SOME of the spaces, so the raw block starts mid-run; the resulting span ("  הים" ->
        // "הים") then looks like a span-boundary artifact and IsMeaningfulSuggestion discards it,
        // losing the correction. Covering the whole run makes the change unambiguous.
        while (s > 0 && s < normOrig.Length && char.IsWhiteSpace(normOrig[s]) && char.IsWhiteSpace(normOrig[s - 1]))
            s--;
        while (e < normOrig.Length && e > 0 && char.IsWhiteSpace(normOrig[e]) && char.IsWhiteSpace(normOrig[e - 1]))
            e++;

        while (s > 0 && IsWordChar(normOrig[s - 1]))
            s--;
        while (e < normOrig.Length && IsWordChar(normOrig[e]))
            e++;

        if (s == e)
        {
            while (s > 0 && !char.IsWhiteSpace(normOrig[s - 1]))
                s--;
            while (e < normOrig.Length && !char.IsWhiteSpace(normOrig[e]))
                e++;
        }

        return (s, e);
    }

    /// <summary>
    /// Drops the leading and trailing whole words <paramref name="suggested"/> shares with the original span
    /// [start, end), returning the tightened span and suggestion. A cut is taken only on a word boundary in
    /// both strings, so "ל הראות" -> "להראות" keeps the join whole (the shared "הראות" starts mid-word on the
    /// suggested side) while "Second sentence should be removed. Third" -> "Third" becomes a clean deletion.
    /// NON-DEGENERACY: the original side is never emptied. The client anchors by searching for OriginalText and
    /// treats an empty needle as stale (suggestion-anchor.service.ts), so Apply would do nothing. When the cuts
    /// would meet, it gives back the least of the trailing cut that leaves a word, then the leading cut; any
    /// smaller cut of shared affixes describes the same replacement. An empty suggested side (a deletion) is fine.
    /// </summary>
    private static (int Start, int End, string Suggested) TrimCommonWholeWordAffixes(
        string normOrig, int start, int end, string suggested)
    {
        var orig = normOrig[start..end];

        // Leading common run. Indices coincide on both sides, so one boundary check covers both.
        var maxPrefix = Math.Min(orig.Length, suggested.Length);
        var prefix = 0;
        while (prefix < maxPrefix && orig[prefix] == suggested[prefix])
            prefix++;
        while (prefix > 0 && !char.IsWhiteSpace(orig[prefix - 1]))
            prefix--;

        // Trailing common run, measured from each end independently.
        var maxSuffix = Math.Min(orig.Length - prefix, suggested.Length - prefix);
        var suffix = 0;
        while (suffix < maxSuffix && orig[orig.Length - 1 - suffix] == suggested[suggested.Length - 1 - suffix])
            suffix++;

        // Walk the trailing cut down to the LARGEST value that is a word start on both sides AND leaves
        // a non-empty original span (NON-DEGENERACY above). Both conditions in one loop deliberately: a
        // cut that empties the span is rejected exactly like a mid-word one, so the search lands on the
        // next legal cut rather than abandoning the trim altogether. For "abc def" -> "abc xyz def" the
        // whole tail is one word, so this bottoms out at 0 and the span stays "def" -> "xyz def"; where
        // the shared tail spans several words it gives back only the last of them.
        while (suffix > 0
               && (start + prefix >= end - suffix
                   || !(IsAtWordStart(orig, orig.Length - suffix) && IsAtWordStart(suggested, suggested.Length - suffix))))
            suffix--;

        // maxSuffix bounds suffix by orig.Length - prefix, so the two cuts can meet but never cross. If
        // the span is still empty at suffix == 0 the ENTIRE original span is the shared prefix (orig
        // "def " vs suggested "def xyz"); drop the leading cut too and cover the original span whole.
        if (start + prefix >= end)
            prefix = 0;

        return (start + prefix, end - suffix, suggested[prefix..(suggested.Length - suffix)]);
    }

    /// <summary>
    /// True when <paramref name="index"/> begins a word in <paramref name="text"/>: either the very
    /// start of the string, or immediately preceded by whitespace. An out-of-range index (beyond the
    /// end of the string) is never a word start.
    /// </summary>
    private static bool IsAtWordStart(string text, int index) =>
        index <= 0 || (index <= text.Length && char.IsWhiteSpace(text[index - 1]));

    /// <summary>
    /// True when replacing each sub-range with its mapped result text - and leaving the gaps between
    /// them untouched - rebuilds exactly the result slice the whole merged range maps to. This is the
    /// same operation the editor performs when the user accepts suggestions one at a time, so it is
    /// the precise safety condition for splitting a merged range into several suggestions.
    /// </summary>
    private static bool SubRangesReproduceResult(
        string normOrig,
        string normResult,
        IList<DiffPlex.Model.DiffBlock> diffBlocks,
        int mStart,
        int mEnd,
        List<(int Start, int End)> subRanges)
    {
        var expectedStart = OrigToResultPos(mStart, diffBlocks);
        var expectedEnd = OrigToResultPos(mEnd, diffBlocks, includeInsertionAtPos: true);
        expectedStart = Math.Max(0, Math.Min(expectedStart, normResult.Length));
        expectedEnd = Math.Max(expectedStart, Math.Min(expectedEnd, normResult.Length));
        var expected = normResult[expectedStart..expectedEnd];

        var rebuilt = new System.Text.StringBuilder();
        var cursor = mStart;
        foreach (var (s, e) in subRanges.OrderBy(r => r.Start))
        {
            if (s < cursor || e > mEnd)
                return false; // overlapping or out-of-range sub-range - not verifiable, do not split

            rebuilt.Append(normOrig, cursor, s - cursor); // unchanged gap between sub-ranges

            var rStart = OrigToResultPos(s, diffBlocks);
            var rEnd = OrigToResultPos(e, diffBlocks, includeInsertionAtPos: true);
            rStart = Math.Max(0, Math.Min(rStart, normResult.Length));
            rEnd = Math.Max(rStart, Math.Min(rEnd, normResult.Length));
            rebuilt.Append(normResult, rStart, rEnd - rStart);

            cursor = e;
        }
        rebuilt.Append(normOrig, cursor, mEnd - cursor);

        return string.Equals(rebuilt.ToString(), expected, StringComparison.Ordinal);
    }

    /// <summary>
    /// True when every diff block intersecting the original range [start, end) deletes only
    /// whitespace characters (and at least one such block exists). This identifies a word-join
    /// correction (a space was removed between words) that must not be split into per-word ranges.
    /// Pure insertions (DeleteCountA == 0) are ignored here: a join is driven by the whitespace the
    /// original loses, and an insertion alone never inflates the original word count.
    /// </summary>
    private static bool IsWhitespaceOnlyEdit(
        IList<DiffPlex.Model.DiffBlock> diffBlocks, string normOrig, int start, int end)
    {
        var sawDeletion = false;
        foreach (var block in diffBlocks)
        {
            if (block.DeleteCountA == 0)
                continue;
            var s = block.DeleteStartA;
            var e = s + block.DeleteCountA;
            if (e <= start || s >= end) continue; // block does not touch this range

            for (var i = s; i < e && i < normOrig.Length; i++)
            {
                if (!char.IsWhiteSpace(normOrig[i]))
                    return false; // a non-whitespace deletion → not a pure word-join
            }
            sawDeletion = true;
        }
        return sawDeletion;
    }

    private static int CountWords(string text, int start, int end)
    {
        var count = 0;
        var inWord = false;
        for (var i = start; i < end && i < text.Length; i++)
        {
            if (IsWordChar(text[i]))
            {
                if (!inWord) { count++; inWord = true; }
            }
            else
            {
                inWord = false;
            }
        }
        return count;
    }

    private static IEnumerable<(int Start, int End)> SplitRangeByWords(string text, int start, int end, int maxWordsPerSegment)
    {
        var i = start;
        var length = Math.Min(end, text.Length);
        var segStart = start;
        var wordCountInSeg = 0;

        while (i < length)
        {
            while (i < length && !IsWordChar(text[i])) i++;
            if (i >= length) break;

            var wordStart = i;
            while (i < length && IsWordChar(text[i])) i++;
            var wordEnd = i;

            if (wordCountInSeg == 0)
            {
                segStart = wordStart;
            }
            wordCountInSeg++;

            // If we've reached maxWordsPerSegment, close this segment at the end of the last word.
            if (wordCountInSeg >= maxWordsPerSegment)
            {
                var segEnd = wordEnd;
                yield return (segStart, segEnd);
                wordCountInSeg = 0;
            }
        }

        if (wordCountInSeg > 0)
        {
            yield return (segStart, length);
        }
    }

    /// <summary>
    /// Compute suggestions for a structured LineEditResult by mapping each suggestion's original fragment
    /// back to the original document text via IndexOf (same as the existing frontend implementation).
    /// </summary>
    public List<AnalysisSuggestion> ComputeLineEditSuggestions(LineEditResult structured, string originalText)
    {
        var suggestions = new List<AnalysisSuggestion>();
        if (structured?.Suggestions == null || structured.Suggestions.Count == 0)
            return suggestions;
        var normalizedDocument = TextNormalization.NormalizeTextForAnalysis(originalText);

        var searchStart = 0;
        foreach (var s in structured.Suggestions)
        {
            var original = s.Original ?? string.Empty;
            var suggested = s.Suggested ?? string.Empty;
            var reason = s.Reason;
            var category = s.Category;

            if (string.IsNullOrWhiteSpace(original) && string.IsNullOrWhiteSpace(suggested))
                continue;

            var normalizedOriginal = TextNormalization.NormalizeTextForAnalysis(original);
            var idx = normalizedDocument.IndexOf(normalizedOriginal, searchStart, StringComparison.Ordinal);
            if (idx < 0)
            {
                // Unable to map this suggestion back into the normalized document text; skip it
                // so we don't persist a suggestion with invalid or misleading offsets.
                continue;
            }

            var startOffset = idx;
            var endOffset = idx + normalizedOriginal.Length;
            searchStart = endOffset;

            suggestions.Add(new AnalysisSuggestion
            {
                StartOffset = startOffset,
                EndOffset = endOffset,
                OriginalText = original,
                SuggestedText = suggested,
                Reason = reason,
                Category = category,
                ContextBefore = normalizedDocument[Math.Max(0, startOffset - 50)..startOffset],
                ContextAfter = normalizedDocument[endOffset..Math.Min(normalizedDocument.Length, endOffset + 50)]
            });
        }

        return suggestions;
    }

    /// <summary>
    /// Navigate-only suggestions for a ConsistencyAnalysis result, each issue's span located in the normalized
    /// document text (offsets in normalized space). A blank span, or one absent from the analyzed text (quoted
    /// from PRECEDING/FOLLOWING context), is not navigable in this unit and is dropped, as
    /// ComputeLineEditSuggestions drops unmatched spans; no null-offset item is emitted.
    /// Issues arrive in significance order, not document order, so each is searched from offset 0, never from a
    /// cursor. It takes the first occurrence no earlier issue claimed, so repeated identical spans stay distinct;
    /// when every occurrence is claimed (issue types often quote the same passage) it falls back to the first.
    /// </summary>
    public List<AnalysisSuggestion> ComputeConsistencyIssueSuggestions(
        IReadOnlyList<ConsistencyIssue> issues,
        string inputText)
    {
        var suggestions = new List<AnalysisSuggestion>();
        if (issues == null || issues.Count == 0)
            return suggestions;

        var normalizedDocument = TextNormalization.NormalizeTextForAnalysis(inputText);
        // Track ranges already claimed by earlier issues so two issues sharing identical span text map
        // to the first then the second occurrence (preserving the RepeatedPhrase behavior).
        var consumed = new List<(int Start, int End)>();

        foreach (var issue in issues)
        {
            var rawSpan = issue.Span ?? string.Empty;
            var normalizedSpan = TextNormalization.NormalizeTextForAnalysis(rawSpan);
            var category = "consistency-" + (issue.Type ?? string.Empty).Trim().ToLowerInvariant();
            var reason = issue.Description;

            if (string.IsNullOrWhiteSpace(normalizedSpan))
            {
                // No span text at all - not navigable, so drop the issue (no fallback item).
                continue;
            }

            // Scan every occurrence of the span from offset 0 (independent of issue emission order).
            // Prefer the first occurrence whose [start,end) range does not overlap a range already
            // claimed by an earlier issue, so genuinely repeated identical phrases map to successive
            // positions. Remember the very first occurrence regardless of overlap: it is the fallback
            // anchor when no distinct occurrence is free.
            var firstStart = -1;
            var startOffset = -1;
            var fromIndex = 0;
            while (true)
            {
                var idx = normalizedDocument.IndexOf(normalizedSpan, fromIndex, StringComparison.Ordinal);
                if (idx < 0)
                    break;

                var candidateStart = idx;
                var candidateEnd = idx + normalizedSpan.Length;

                if (firstStart < 0)
                    firstStart = candidateStart;

                var overlaps = false;
                foreach (var (cStart, cEnd) in consumed)
                {
                    if (candidateStart < cEnd && cStart < candidateEnd)
                    {
                        overlaps = true;
                        break;
                    }
                }

                if (!overlaps)
                {
                    startOffset = candidateStart;
                    break;
                }

                // This occurrence is already claimed; advance one character past its start to find the
                // next occurrence (handles overlapping repeats too).
                fromIndex = idx + 1;
            }

            if (firstStart < 0)
            {
                // Span is not an exact substring of the analyzed text. Before dropping, try a CONSERVATIVE
                // near-match: the model frequently mis-quotes a span by a 1-2 char morphological slip
                // (e.g. Hebrew present "ועוצר" written as past "ועצר"), which would otherwise lose a real,
                // detected issue. We accept a near-match ONLY when (1) the span shares a verbatim multi-word
                // run covering >= 25% of its length with the body, (2) the best window is within a hard cap
                // of 4 edits, and (3) the window is unambiguous. Anything looser is dropped so a span quoted
                // from PRECEDING/FOLLOWING context (genuinely absent here) cannot falsely anchor into the body.
                var nearMatch = FindUniqueNearMatch(normalizedDocument, normalizedSpan);
                if (nearMatch is null)
                {
                    // No exact match and no safe near-match - the span is out of target (e.g. quoted from
                    // PRECEDING/FOLLOWING context) and therefore not navigable in this unit, so drop it.
                    continue;
                }

                var (nearStart, nearEnd) = nearMatch.Value;

                // Snap the near-match window to whole-word boundaries. The fallback uses a FIXED-LENGTH
                // window, but a mis-quote that differs in LENGTH (an inserted/deleted char, e.g. Hebrew
                // "ועצר" for the document's "ועוצר") makes that window off by the length delta at one end -
                // so it can start or end MID-WORD (e.g. highlighting "וא" instead of "הוא", shaving the
                // leading "ה"). Expand the window outward over any clipped word so the highlight is always
                // clean, navigable whole words (the snap stops at whitespace/punctuation, so it completes
                // the partial word without swallowing a following separate word or adjacent punctuation).
                // Scoped to the near-match fallback ONLY: the exact-match path is already verbatim/word-aligned.
                (nearStart, nearEnd) = SnapToWordBoundaries(normalizedDocument, nearStart, nearEnd);

                // Unlike the exact path, the near path does not read `consumed`: FindUniqueNearMatch returns
                // only an unambiguous window, so there is no other occurrence to move to, and issues sharing
                // one span are all kept on it, as the exact path's first-occurrence fallback does. It still
                // records the window so a later exact-match issue prefers another occurrence.
                consumed.Add((nearStart, nearEnd));

                // Anchor to the REAL document text of the (snapped) window, not the model's mis-quoted span,
                // so the highlight covers actual, navigable whole-word text.
                var nearText = normalizedDocument[nearStart..nearEnd];
                suggestions.Add(new AnalysisSuggestion
                {
                    StartOffset = nearStart,
                    EndOffset = nearEnd,
                    OriginalText = nearText,
                    SuggestedText = string.Empty,
                    Reason = reason,
                    Category = category,
                    ContextBefore = normalizedDocument[Math.Max(0, nearStart - 50)..nearStart],
                    ContextAfter = normalizedDocument[nearEnd..Math.Min(normalizedDocument.Length, nearEnd + 50)]
                });
                continue;
            }

            // No distinct (non-overlapping) occurrence was free, but the span IS in the text. This is the
            // common case where different issue types (tense vs POV/register) quote the same or
            // overlapping passage and it appears only once. Fall back to the first occurrence so every
            // issue with a valid in-text anchor is kept rather than silently dropped.
            if (startOffset < 0)
                startOffset = firstStart;

            var endOffset = startOffset + normalizedSpan.Length;

            consumed.Add((startOffset, endOffset));

            suggestions.Add(new AnalysisSuggestion
            {
                StartOffset = startOffset,
                EndOffset = endOffset,
                OriginalText = rawSpan,
                SuggestedText = string.Empty,
                Reason = reason,
                Category = category,
                ContextBefore = normalizedDocument[Math.Max(0, startOffset - 50)..startOffset],
                ContextAfter = normalizedDocument[endOffset..Math.Min(normalizedDocument.Length, endOffset + 50)]
            });
        }

        return suggestions;
    }

    /// <summary>
    /// Near-match anchor for a consistency span that is not an exact substring of <paramref name="document"/>.
    /// Returns the [start,end) of the best window only when (a) the span shares a verbatim multi-word run with
    /// the document covering at least <see cref="MinWordRunFractionOfSpan"/> of its length (a morphological
    /// mis-quote keeps one, a span quoted from surrounding context shares at most a short stopword run), and only
    /// windows aligned on that run are tried; (b) its Levenshtein distance is within a threshold capped at
    /// <see cref="MaxNearMatchEditDistance"/>; (c) no non-overlapping window ties that best distance. Otherwise
    /// null, so the span is dropped rather than guessed.
    /// </summary>
    private static (int Start, int End)? FindUniqueNearMatch(string document, string span)
    {
        if (string.IsNullOrEmpty(span) || string.IsNullOrEmpty(document))
            return null;
        if (span.Length > document.Length)
            return null;

        // (a) Require a verbatim multi-word run shared with the document, covering a meaningful fraction of
        // the span. No run (or only a short stopword run) -> not a morphological mis-quote of any body
        // window -> drop. This is the primary guard against re-admitting out-of-unit context-bleed spans,
        // and it also gives us the candidate-window anchor (so we never scan every document offset).
        var fragment = LongestExactWordRunSubstring(document, span, out var fragmentOffsetInSpan);
        if (string.IsNullOrEmpty(fragment))
            return null;
        if (fragment.Length < MinWordRunFractionOfSpan * span.Length)
            return null;

        // (b) Hard-cap the edit budget. A real morphological slip is 1-2 edits; the percentage threshold is
        // kept only as an UPPER bound so short spans are not over-budgeted, but it can never exceed the cap.
        var threshold = Math.Min(
            Math.Max(2, (int)Math.Ceiling(0.12 * span.Length)),
            MaxNearMatchEditDistance);

        // Candidate window starts, aligned so the exact word-run fragment lands where it sits in the span.
        var candidateStarts = CollectNearMatchCandidateStarts(document, fragment, fragmentOffsetInSpan);

        // For tolerance to small length differences (an inserted/deleted char shifts the true end),
        // test a few window lengths around the span length at each candidate start.
        var bestStart = -1;
        var bestEnd = -1;
        var bestDistance = int.MaxValue;
        var bestIsTied = false;

        foreach (var start in candidateStarts)
        {
            for (var len = span.Length - threshold; len <= span.Length + threshold; len++)
            {
                if (len <= 0)
                    continue;
                if (start + len > document.Length)
                    continue;

                var window = document.Substring(start, len);
                var distance = BoundedLevenshtein(window, span, threshold);
                if (distance > threshold)
                    continue;

                if (distance < bestDistance)
                {
                    bestDistance = distance;
                    bestStart = start;
                    bestEnd = start + len;
                    bestIsTied = false;
                }
                else if (distance == bestDistance && bestStart >= 0)
                {
                    // Another window ties the current best. Overlapping windows (same region, slightly
                    // different length) are the SAME match; a non-overlapping tie is a true ambiguity.
                    var overlaps = start < bestEnd && bestStart < start + len;
                    if (!overlaps)
                        bestIsTied = true;
                }
            }
        }

        if (bestStart < 0)
            return null; // no window within the tight threshold

        if (bestIsTied)
            return null; // ambiguous - two non-overlapping windows equally good; do not guess

        return (bestStart, bestEnd);
    }

    /// <summary>
    /// Expand a [start,end) window so neither end clips a word in <paramref name="text"/>: move the start
    /// back over any partial word it begins inside, and the end forward over any partial word it ends
    /// inside. "Word" here means a run of word characters (letters/digits); the scan STOPS at whitespace
    /// OR punctuation. Used to clean up a near-match fallback window that, because it is fixed-length while
    /// the mis-quote differs in length (insertion/deletion), can land mid-word at one end (e.g. clipping a
    /// leading "ה" so "הוא" becomes "וא"). Stopping at punctuation - not just whitespace - means we only
    /// complete the clipped word: we never swallow a following SEPARATE word, and we never absorb adjacent
    /// punctuation that the window legitimately stopped before (e.g. a trailing comma).
    /// </summary>
    private static (int Start, int End) SnapToWordBoundaries(string text, int start, int end)
    {
        if (string.IsNullOrEmpty(text))
            return (start, end);

        start = Math.Max(0, Math.Min(start, text.Length));
        end = Math.Max(start, Math.Min(end, text.Length));

        while (start > 0 && IsWordChar(text[start - 1]))
            start--;

        while (end < text.Length && IsWordChar(text[end]))
            end++;

        return (start, end);
    }

    /// <summary>
    /// Build the set of candidate window start offsets for the near-match search by aligning a window to
    /// every occurrence of the distinctive exact word-run <paramref name="fragment"/> in the document, so
    /// that fragment lands where it sits inside the span (<paramref name="fragmentOffsetInSpan"/>). The
    /// caller (<see cref="FindUniqueNearMatch"/>) only invokes this once a non-empty, sufficiently long
    /// fragment is established, so there is no full-document fallback scan: a span with no distinctive
    /// shared run is dropped before reaching here.
    /// </summary>
    private static IEnumerable<int> CollectNearMatchCandidateStarts(
        string document, string fragment, int fragmentOffsetInSpan)
    {
        var starts = new HashSet<int>();
        if (string.IsNullOrEmpty(fragment))
            return starts;

        var from = 0;
        while (true)
        {
            var idx = document.IndexOf(fragment, from, StringComparison.Ordinal);
            if (idx < 0)
                break;
            var windowStart = idx - fragmentOffsetInSpan;
            if (windowStart >= 0 && windowStart < document.Length)
                starts.Add(windowStart);
            from = idx + 1;
        }

        return starts;
    }

    /// <summary>
    /// Find the longest contiguous run of whole words in <paramref name="span"/> that appears verbatim
    /// in <paramref name="document"/>. Returns that fragment and its character offset within the span,
    /// or empty when no multi-character word-run from the span is a document substring.
    /// </summary>
    private static string LongestExactWordRunSubstring(string document, string span, out int offsetInSpan)
    {
        offsetInSpan = 0;
        var words = SplitWordsWithOffsets(span);
        if (words.Count == 0)
            return string.Empty;

        var best = string.Empty;
        for (var startWord = 0; startWord < words.Count; startWord++)
        {
            for (var endWord = words.Count - 1; endWord >= startWord; endWord--)
            {
                var startChar = words[startWord].Offset;
                var endChar = words[endWord].Offset + words[endWord].Length;
                var candidate = span.Substring(startChar, endChar - startChar);
                if (candidate.Length <= best.Length)
                    continue; // cannot beat current best
                if (document.IndexOf(candidate, StringComparison.Ordinal) >= 0)
                {
                    best = candidate;
                    offsetInSpan = startChar;
                }
            }
        }

        return best;
    }

    private static List<(int Offset, int Length)> SplitWordsWithOffsets(string s)
    {
        var words = new List<(int Offset, int Length)>();
        var i = 0;
        while (i < s.Length)
        {
            while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
            if (i >= s.Length) break;
            var start = i;
            while (i < s.Length && !char.IsWhiteSpace(s[i])) i++;
            words.Add((start, i - start));
        }
        return words;
    }

    /// <summary>
    /// Levenshtein edit distance between <paramref name="a"/> and <paramref name="b"/>, short-circuiting
    /// to <c>threshold + 1</c> as soon as the whole row exceeds the threshold (so far-apart strings cost
    /// little). Used by the near-match anchor to reject anything outside the tight threshold cheaply.
    /// </summary>
    private static int BoundedLevenshtein(string a, string b, int threshold)
    {
        if (Math.Abs(a.Length - b.Length) > threshold)
            return threshold + 1;

        var prev = new int[b.Length + 1];
        var curr = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++)
            prev[j] = j;

        for (var i = 1; i <= a.Length; i++)
        {
            curr[0] = i;
            var rowMin = curr[0];
            for (var j = 1; j <= b.Length; j++)
            {
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                curr[j] = Math.Min(Math.Min(prev[j] + 1, curr[j - 1] + 1), prev[j - 1] + cost);
                if (curr[j] < rowMin) rowMin = curr[j];
            }
            if (rowMin > threshold)
                return threshold + 1; // every alignment already exceeds the threshold

            (prev, curr) = (curr, prev);
        }

        return prev[b.Length];
    }

    private static bool IsMeaningfulSuggestion(AnalysisSuggestion s)
    {
        if (string.Equals(s.OriginalText, s.SuggestedText, StringComparison.Ordinal))
            return false;

        var orig = s.OriginalText ?? string.Empty;
        var sug = s.SuggestedText ?? string.Empty;
        var o = orig.Trim();
        var g = sug.Trim();
        if (string.Equals(o, g, StringComparison.Ordinal))
        {
            // Trimming makes them equal, so the ONLY change is leading/trailing whitespace on the
            // span. That is usually a span-boundary artifact (drop it) - UNLESS removing that
            // whitespace genuinely changes adjacency, i.e. it sat between this token and a
            // neighbouring non-whitespace character (e.g. a stray space before a period:
            // "מסמיקה ." → "מסמיקה."). In that case it is a real punctuation/spacing correction.
            var droppedTrailing = orig.Length > sug.Length && EndsWithWhitespace(orig) && !EndsWithWhitespace(sug);
            var droppedLeading = orig.Length > sug.Length && StartsWithWhitespace(orig) && !StartsWithWhitespace(sug);

            var contextAfter = s.ContextAfter ?? string.Empty;
            var contextBefore = s.ContextBefore ?? string.Empty;
            var realTrailingFix = droppedTrailing && contextAfter.Length > 0 && !char.IsWhiteSpace(contextAfter[0]);
            var realLeadingFix = droppedLeading && contextBefore.Length > 0 && !char.IsWhiteSpace(contextBefore[^1]);

            return realTrailingFix || realLeadingFix;
        }

        return true;
    }

    private static bool EndsWithWhitespace(string s) => s.Length > 0 && char.IsWhiteSpace(s[^1]);
    private static bool StartsWithWhitespace(string s) => s.Length > 0 && char.IsWhiteSpace(s[0]);

    private static bool IsWordChar(char c) =>
        char.IsLetterOrDigit(c);

}
