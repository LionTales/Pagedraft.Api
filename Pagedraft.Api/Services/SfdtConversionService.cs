using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Syncfusion.DocIO;
using Syncfusion.DocIO.DLS;
using Syncfusion.EJ2.DocumentEditor;

namespace Pagedraft.Api.Services;

public class SfdtConversionService
{
    private readonly ILogger<SfdtConversionService>? _logger;

    public SfdtConversionService()
    {
    }

    public SfdtConversionService(ILogger<SfdtConversionService> logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// Converts a chapter's body elements to SFDT JSON and plain text.
    /// <para>
    /// Pass the source document's <paramref name="footnotes"/> and <paramref name="endnotes"/> whenever the
    /// body can hold a <c>w:footnoteReference</c> / <c>w:endnoteReference</c>: without the matching part in the
    /// minimal package Syncfusion's DocIO parser NREs on the reference and the whole import fails.
    /// </para>
    /// </summary>
    public SfdtConversionResult ConvertToSfdt(
        List<OpenXmlElement> bodyElements,
        Footnotes? footnotes = null,
        Endnotes? endnotes = null)
    {
        if (bodyElements == null || bodyElements.Count == 0)
        {
            var emptySfdt = "{\"sections\":[{\"blocks\":[]}]}";
            return new SfdtConversionResult { SfdtJson = emptySfdt, PlainText = "", WordCount = 0 };
        }

        try
        {
            return BuildSfdtFromBodyElements(bodyElements, footnotes, endnotes);
        }
        catch (NullReferenceException ex)
        {
            _logger?.LogWarning(ex,
                "ConvertToSfdt hit NullReferenceException while building SFDT from {Count} body elements.",
                bodyElements.Count);
            throw new InvalidOperationException(
                "This document could not be parsed. It may contain unsupported elements (e.g. equations, content controls, or special formatting). Try saving a copy with simpler formatting or paste the content into a new document.",
                ex);
        }
        catch (Exception ex) when (ex.GetType().FullName?.StartsWith("Syncfusion.", StringComparison.Ordinal) == true)
        {
            _logger?.LogWarning(ex,
                "ConvertToSfdt hit Syncfusion exception while building SFDT from {Count} body elements.",
                bodyElements.Count);
            throw new InvalidOperationException(
                "This document could not be parsed. It may contain unsupported elements (e.g. equations, content controls, or special formatting). Try saving a copy with simpler formatting or paste the content into a new document.",
                ex);
        }
    }

    /// <summary>
    /// Converts SFDT JSON back to DOCX bytes for export.
    /// <para>
    /// Before saving, <see cref="ExportBidiFontNormalizer"/> replaces Word's charset-variant font names
    /// (<c>"Calibri (Hebrew)"</c>, which a paste from Word stores in the SFDT) with the real face, and on a
    /// Hebrew book (<see cref="LanguageTags.IsHebrew"/> of <paramref name="bookLanguage"/>) stamps he-IL as the
    /// complex-script language of every run that has none. Without it the export names a font no machine has,
    /// and copying the file out of Word and pasting it back turned the Hebrew into Latin-1.
    /// </para>
    /// <para>
    /// A null <paramref name="bookLanguage"/> means "no language given" and is not Hebrew. The export never passes
    /// one: it resolves the book's language once with <see cref="Analysis.BaselineLanguageResolver.Normalize"/> (null or
    /// blank is the product default, Hebrew) and hands the same value to this conversion and to the proofread
    /// annotation's strings.
    /// </para>
    /// <para>
    /// On a Hebrew book it also makes right-to-left the default paragraph direction (Normal style and every
    /// section, <see cref="ExportBidiFontNormalizer.ApplyRightToLeftDefaults"/>). The stored SFDT carries no
    /// paragraph direction for imported prose, so without it Word laid the whole export out left-to-right.
    /// Any other language is exported exactly as before.
    /// </para>
    /// </summary>
    public byte[] ConvertSfdtToDocx(string sfdtJson, string? bookLanguage = null)
    {
        using var docIoDocument = Syncfusion.EJ2.DocumentEditor.WordDocument.Save(sfdtJson);
        var hebrew = LanguageTags.IsHebrew(bookLanguage);
        var changedFormats = ExportBidiFontNormalizer.Apply(docIoDocument, hebrew);
        var changedDirections = hebrew ? ExportBidiFontNormalizer.ApplyRightToLeftDefaults(docIoDocument) : 0;
        if (changedFormats > 0 || changedDirections > 0)
        {
            _logger?.LogDebug(
                "ConvertSfdtToDocx cleaned complex-script font data on {ChangedFormats} character formats and set right-to-left on {ChangedDirections} style/section defaults",
                changedFormats,
                changedDirections);
        }

        using var outStream = new MemoryStream();
        docIoDocument.Save(outStream, Syncfusion.DocIO.FormatType.Docx);
        return outStream.ToArray();
    }

    /// <summary>
    /// Core DOCX -> SFDT conversion shared by ConvertToSfdt and CreateMinimalSfdtFromText.
    /// Builds a minimal DOCX from the body elements and round-trips it through the
    /// Syncfusion library so the resulting SFDT is one that WordDocument.Save can parse
    /// back (i.e. GetTextFromSfdt yields the original text).
    /// </summary>
    private static SfdtConversionResult BuildSfdtFromBodyElements(
        List<OpenXmlElement> bodyElements,
        Footnotes? footnotes = null,
        Endnotes? endnotes = null)
    {
        using var docxStream = BuildMinimalDocx(bodyElements, footnotes, endnotes);
        docxStream.Position = 0;

        using var docIoDocument = new Syncfusion.DocIO.DLS.WordDocument(docxStream, Syncfusion.DocIO.FormatType.Docx);
        var plainText = GetBodyTextWithoutNotes(docIoDocument);
        var wordCount = CountWords(plainText);
        docIoDocument.Dispose();
        docxStream.Position = 0;

        var sfdtDocument = Syncfusion.EJ2.DocumentEditor.WordDocument.Load(docxStream, Syncfusion.EJ2.DocumentEditor.FormatType.Docx);
        var sfdtJson = JsonConvert.SerializeObject(sfdtDocument);
        sfdtDocument.Dispose();

        return new SfdtConversionResult { SfdtJson = sfdtJson, PlainText = plainText.Trim(), WordCount = wordCount };
    }

    /// <summary>The minimal DOCX package one chapter is converted from (internal so tests can read the package).</summary>
    internal static MemoryStream BuildMinimalDocx(
        List<OpenXmlElement> bodyElements,
        Footnotes? footnotes,
        Endnotes? endnotes)
    {
        var stream = new MemoryStream();
        using (var doc = WordprocessingDocument.Create(stream, DocumentFormat.OpenXml.WordprocessingDocumentType.Document))
        {
            var mainPart = doc.AddMainDocumentPart();
            // Drop SectionProperties: Word's trailing body sectPr often carries header/footer
            // relationship ids. Those parts are not copied into this minimal package, and
            // Syncfusion NullRefs (or throws) when it tries to resolve them. Page layout is
            // irrelevant to chapter SFDT — prose paragraphs/tables are what matter.
            var safeElements = bodyElements
                .Where(e => e is not SectionProperties)
                .Select(e => (OpenXmlElement)e.CloneNode(true))
                .ToArray();
            // Word's charset-variant names ("Calibri (Hebrew)") in the manuscript's run fonts would be stored in
            // the chapter SFDT verbatim, the same name the paste pre-pass and the export cleanup remove.
            // The clones are renamed, never the caller's elements.
            foreach (var element in safeElements) PseudoBidiFontNames.StripFromRunFonts(element);
            mainPart.Document = new DocumentFormat.OpenXml.Wordprocessing.Document(
                new Body(safeElements)
            );
            mainPart.Document.Save();

            // A footnote/endnote reference resolves its id against these parts. Each part holds the
            // separator notes plus only the notes this chapter's body references, so the work per chapter
            // follows its own notes, not the whole book's. Like the body, a note carries its content only:
            // the targets of its links and images are not in this package.
            if (footnotes != null)
            {
                var referenced = ReferencedNoteIds(safeElements, "footnoteReference");
                var notes = CloneSeparatorAndReferencedNotes(footnotes, referenced);
                PseudoBidiFontNames.StripFromRunFonts(notes);
                mainPart.AddNewPart<FootnotesPart>().Footnotes = notes;
            }
            if (endnotes != null)
            {
                var referenced = ReferencedNoteIds(safeElements, "endnoteReference");
                var notes = CloneSeparatorAndReferencedNotes(endnotes, referenced);
                PseudoBidiFontNames.StripFromRunFonts(notes);
                mainPart.AddNewPart<EndnotesPart>().Endnotes = notes;
            }
        }
        return stream;
    }

    private const string WordprocessingMlNamespace = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";

    /// <summary>
    /// The note ids the body's references point at. A reference is matched by its local name and namespace
    /// and its <c>w:id</c> read from the raw attributes, because the SDK loads some valid containers
    /// (<c>w:smartTag</c> and the runs inside it) as unknown elements, which a typed scan does not see.
    /// </summary>
    private static HashSet<long> ReferencedNoteIds(IEnumerable<OpenXmlElement> bodyElements, string referenceLocalName)
    {
        var ids = new HashSet<long>();
        foreach (var reference in bodyElements.SelectMany(e => e.Descendants()))
        {
            if (reference.LocalName != referenceLocalName || reference.NamespaceUri != WordprocessingMlNamespace)
                continue;
            var id = reference.GetAttributes()
                .FirstOrDefault(a => a.LocalName == "id" && a.NamespaceUri == WordprocessingMlNamespace).Value;
            if (long.TryParse(id, System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture, out var value))
                ids.Add(value);
        }
        return ids;
    }

    /// <summary>
    /// A copy of a footnotes or endnotes part holding its separator notes (any <c>w:type</c> other than
    /// normal; the id never decides, since a normal note may have any id, 0 included) and the notes whose ids
    /// are in <paramref name="referencedIds"/>; every other child is kept as is.
    /// The part's own attributes and namespace declarations are kept, so the copy is a valid notes part.
    /// </summary>
    private static T CloneSeparatorAndReferencedNotes<T>(T notesPart, HashSet<long> referencedIds)
        where T : OpenXmlCompositeElement
    {
        var copy = (T)notesPart.CloneNode(false);
        foreach (var child in notesPart.ChildElements)
        {
            if (child is FootnoteEndnoteType note && !IsSeparatorNote(note)
                && !(note.Id?.HasValue == true && referencedIds.Contains(note.Id.Value)))
                continue;
            copy.AppendChild(child.CloneNode(true));
        }
        return copy;
    }

    private static bool IsSeparatorNote(FootnoteEndnoteType note)
        => note.Type?.HasValue == true && note.Type.Value != FootnoteEndnoteValues.Normal;

    /// <summary>
    /// The document's body text without any footnote or endnote text, and so the text the client reads from
    /// the same SFDT (<c>sfdt-text.ts</c> takes only <c>text</c>/<c>tlp</c>, and a note inline has neither).
    /// <c>GetText()</c> writes a note's text right after its reference, fused to the word before it and
    /// followed by a paragraph break, so every note (both kinds are <see cref="WFootnote"/>, wherever it sits)
    /// is removed from <paramref name="document"/> first. The document is mutated: pass a throwaway instance.
    /// </summary>
    private static string GetBodyTextWithoutNotes(Syncfusion.DocIO.DLS.WordDocument document)
    {
        foreach (var note in FindNotes(document))
        {
            switch (note.Owner)
            {
                case WParagraph paragraph:
                    paragraph.ChildEntities.Remove(note);
                    break;
                case InlineContentControl inline:
                    inline.ParagraphItems.Remove((ParagraphItem)note);
                    break;
            }
        }

        return document.GetText();
    }

    /// <summary>Every footnote and endnote in the document (DocIO models both kinds as <see cref="WFootnote"/>); empty when there is none.</summary>
    private static List<Entity> FindNotes(Syncfusion.DocIO.DLS.WordDocument document)
        => document.FindAllItemsByProperty(EntityType.Footnote, null, null) ?? new List<Entity>();

    /// <summary>
    /// How many footnotes and endnotes a stored SFDT holds; 0 for an empty SFDT. An SFDT DocIO cannot parse also
    /// counts 0 and is logged to <paramref name="logger"/>: every chapter write stores <see cref="GetTextFromSfdt"/>
    /// of the same SFDT as <c>ContentText</c>, which the same parse failure leaves empty, and the split stops at an
    /// empty <c>ContentText</c> before it counts. A failure here means the row's text was extracted by another DocIO
    /// build or written outside <see cref="ChapterService"/>, and the split then runs without asking.
    /// </summary>
    public static int CountNotes(string? sfdtJson, ILogger? logger = null)
    {
        if (string.IsNullOrWhiteSpace(sfdtJson) || sfdtJson == "{}")
            return 0;
        try
        {
            using var document = Syncfusion.EJ2.DocumentEditor.WordDocument.Save(sfdtJson);
            return FindNotes(document).Count;
        }
        catch (Exception ex)
        {
            logger?.LogWarning(
                ex,
                "CountNotes failed to parse SFDT ({Length} chars, {Shape}); counting 0 notes, so the scene split runs without asking.",
                sfdtJson.Length,
                DescribeSfdtShape(sfdtJson));
            return 0;
        }
    }

    /// <summary>
    /// Which SFDT form a stored string looks like, for a log line. It names the form only: any slice of the
    /// string itself can hold manuscript text, which never goes into a log.
    /// </summary>
    private static string DescribeSfdtShape(string sfdtJson)
    {
        var head = sfdtJson.TrimStart();
        if (head.StartsWith("{\"sfdt\"", StringComparison.Ordinal)) return "compressed SFDT";
        if (head.Contains("\"optimizeSfdt\"", StringComparison.Ordinal)) return "optimized SFDT";
        if (head.StartsWith("{", StringComparison.Ordinal)) return "JSON object";
        return "not JSON";
    }

    private static int CountWords(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0;
        return text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
    }

    /// <summary>
    /// Extracts plain text and word count from SFDT JSON (e.g. for ContentText on save).
    /// Normalizes text by stripping Unicode bidi control characters so analysis and proofread
    /// diff stay consistent with the client (avoids punctuation / "identical" suggestion issues for RTL/Hebrew).
    /// </summary>
    public (string PlainText, int WordCount) GetTextFromSfdt(string sfdtJson)
    {
        if (string.IsNullOrWhiteSpace(sfdtJson) || sfdtJson == "{}")
            return ("", 0);
        try
        {
            using var docIoDocument = Syncfusion.EJ2.DocumentEditor.WordDocument.Save(sfdtJson);
            var text = GetBodyTextWithoutNotes(docIoDocument).Trim();
            text = TextNormalization.NormalizeTextForStorage(text);
            return (text, CountWords(text));
        }
        catch (Exception ex)
        {
            // A silent empty result here is what surfaces as the analyzer's
            // "Scene has no content to analyze" error. Log so future malformed
            // SFDT (e.g. a write path emitting a shape WordDocument.Save can't parse)
            // is diagnosable instead of hidden. Return contract is unchanged.
            _logger?.LogWarning(
                ex,
                "GetTextFromSfdt failed to parse SFDT ({Length} chars, {Shape}); returning empty text (analyzer will see this scene as empty).",
                sfdtJson.Length,
                DescribeSfdtShape(sfdtJson));
            return ("", 0);
        }
    }

    /// <summary>
    /// Builds a full, round-trippable SFDT from plain text. Used when creating scenes from auto-split.
    /// One paragraph per newline-separated line so multi-paragraph (and RTL/Hebrew) content survives.
    /// The SFDT is produced through the same DOCX -> Syncfusion library path as import, so it
    /// round-trips through <see cref="GetTextFromSfdt"/> (WordDocument.Save -> GetText) back to
    /// <c>TextNormalization.NormalizeTextForStorage(plainText)</c>. The previous hand-rolled minimal
    /// JSON ({"sections":[{"blocks":[{"inlines":[{"text":...}]}]}]}) parsed to EMPTY text via
    /// WordDocument.Save, which made the analyzer reject auto-split scenes.
    ///
    /// Robustness: if <paramref name="plainText"/> contains XML-invalid control characters (e.g. raw
    /// STX/ETX/BEL), OpenXml throws an <see cref="System.ArgumentException"/> at DOCX-stream flush
    /// time (inside Dispose). The method therefore sanitizes those characters upfront before building
    /// body elements, then falls back to an empty-blocks SFDT if conversion still fails for any reason,
    /// so the caller never gets an unhandled exception propagating as HTTP 500.
    /// </summary>
    public static string CreateMinimalSfdtFromText(string plainText)
    {
        const string EmptySfdt = "{\"sections\":[{\"blocks\":[]}]}";

        if (string.IsNullOrEmpty(plainText))
            return EmptySfdt;

        // Sanitize upfront: strip XML 1.0 invalid control characters before building the DOCX.
        // OpenXml's XmlWriter throws ArgumentException at flush/Dispose time for chars in
        // [0x00-0x08], [0x0B-0x0C], [0x0E-0x1F] — these can appear in plain text copied from
        // corrupted sources. Legal whitespace (\t=0x09, \n=0x0A, \r=0x0D) is preserved.
        var safeText = SanitizeXmlInvalidChars(plainText);

        // Split on \n (handle \r\n by trimming \r) and emit one paragraph per line.
        // A paragraph with no run yields an empty paragraph, preserving blank-line structure.
        var lines = safeText.Replace("\r\n", "\n").Replace("\r", "\n").Split('\n');

        var bodyElements = new List<OpenXmlElement>(lines.Length);
        foreach (var line in lines)
        {
            var paragraph = string.IsNullOrEmpty(line)
                ? new Paragraph()
                : new Paragraph(new Run(new Text(line) { Space = SpaceProcessingModeValues.Preserve }));
            bodyElements.Add(paragraph);
        }

        try
        {
            return BuildSfdtFromBodyElements(bodyElements).SfdtJson;
        }
        catch (NullReferenceException) { /* fall through to empty-blocks fallback */ }
        catch (Exception ex) when (ex.GetType().FullName?.StartsWith("Syncfusion.", StringComparison.Ordinal) == true)
        { /* fall through to empty-blocks fallback */ }
        catch (Exception) { /* any other serialization / conversion error – fall through */ }

        return EmptySfdt;
    }

    /// <summary>
    /// Strips characters that are invalid in XML 1.0 but are NOT the legal whitespace set
    /// (\t = 0x09, \n = 0x0A, \r = 0x0D).  Anything in [0x00-0x08], [0x0B-0x0C], [0x0E-0x1F]
    /// will cause OpenXml or Syncfusion to throw when serializing to DOCX XML.
    /// </summary>
    private static string SanitizeXmlInvalidChars(string text)
    {
        // Fast path: no control chars at all.
        var hasInvalid = false;
        foreach (var c in text)
        {
            if (c < 0x20 && c != '\t' && c != '\n' && c != '\r') { hasInvalid = true; break; }
        }
        if (!hasInvalid) return text;

        var sb = new System.Text.StringBuilder(text.Length);
        foreach (var c in text)
        {
            if (c < 0x20 && c != '\t' && c != '\n' && c != '\r') continue; // strip
            sb.Append(c);
        }
        return sb.ToString();
    }
}
