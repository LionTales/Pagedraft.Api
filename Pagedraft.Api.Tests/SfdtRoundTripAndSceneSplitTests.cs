using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Moq;
using Pagedraft.Api.Data;
using Pagedraft.Api.Hubs;
using Pagedraft.Api.Models;
using Pagedraft.Api.Services;
using Xunit;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace Pagedraft.Api.Tests;

/// <summary>
/// Round-trip coverage for the SFDT the auto-split path emits per scene.
///
/// Regression: <see cref="SfdtConversionService.CreateMinimalSfdtFromText"/> used to emit a
/// hand-rolled minimal SFDT that <see cref="SfdtConversionService.GetTextFromSfdt"/>
/// (WordDocument.Save -> GetText) parsed back to EMPTY text. That empty text made the analyzer
/// reject auto-split scenes with "Scene has no content to analyze." These tests assert the
/// WRITE path (CreateMinimalSfdtFromText) and READ path (GetTextFromSfdt) round-trip to the
/// original text, for single-paragraph, multi-paragraph, and Hebrew/RTL input.
///
/// Note on the watermark: under a valid Syncfusion license (production, Program.cs registers one)
/// GetText() returns clean text. In the unlicensed test host, Syncfusion prepends a "Created with a
/// trial version..." banner. The analyzer ALWAYS pipes scene/chapter text through
/// SyncfusionWatermarkStripper before use, so these tests assert the same READ path the analyzer
/// uses: StripSyncfusionWatermark(GetTextFromSfdt(...)). Comparing both sides through the stripper
/// makes the assertion license-independent (it also collapses runs of whitespace/newlines).
/// </summary>
public class SfdtRoundTripAndSceneSplitTests
{
    private readonly SfdtConversionService _sfdt = new();

    /// <summary>The text the analyzer actually sees: GetTextFromSfdt output with the trial banner stripped.</summary>
    private string AnalyzerReadText(string sfdt)
        => SyncfusionWatermarkStripper.StripSyncfusionWatermark(_sfdt.GetTextFromSfdt(sfdt).PlainText);

    private static string Expected(string input)
        => SyncfusionWatermarkStripper.StripSyncfusionWatermark(TextNormalization.NormalizeTextForStorage(input));

    [Fact]
    public void CreateMinimalSfdtFromText_SingleParagraph_RoundTripsToNormalizedText()
    {
        var input = "The protagonist walked into the room and looked around carefully.";

        var sfdt = SfdtConversionService.CreateMinimalSfdtFromText(input);
        var (_, wordCount) = _sfdt.GetTextFromSfdt(sfdt);

        Assert.Equal(Expected(input), AnalyzerReadText(sfdt));
        Assert.True(wordCount > 0, $"Expected WordCount > 0, got {wordCount}");
    }

    [Fact]
    public void CreateMinimalSfdtFromText_MultiParagraph_RoundTripsToNormalizedText()
    {
        var input = "First paragraph of the scene body.\nSecond paragraph continues the action.\nThird and final paragraph closes it.";

        var sfdt = SfdtConversionService.CreateMinimalSfdtFromText(input);
        var (rawPlainText, wordCount) = _sfdt.GetTextFromSfdt(sfdt);
        var readText = AnalyzerReadText(sfdt);

        Assert.Equal(Expected(input), readText);
        Assert.True(wordCount > 0, $"Expected WordCount > 0, got {wordCount}");

        // All three paragraphs survived the round trip.
        Assert.Contains("First paragraph", readText);
        Assert.Contains("Second paragraph", readText);
        Assert.Contains("Third and final", readText);

        // Boundary assertion: paragraph structure must survive. Assert on the raw (pre-stripper)
        // PlainText to catch a regression where paragraphs are joined with no separator — a
        // collapse that would still pass the Contains checks above but loses the boundary.
        // "body.Second" can only appear if paragraphs 1 and 2 were concatenated with no whitespace.
        // Syncfusion emits '\r' or '\n' between paragraphs, so the raw text will always have at
        // least one of those between "body." and "Second" when structure is intact.
        Assert.DoesNotContain("body.Second", rawPlainText,
            StringComparison.Ordinal);
        // Similarly, paragraphs 2 and 3 must have a separator between them.
        Assert.DoesNotContain("action.Third", rawPlainText,
            StringComparison.Ordinal);
    }

    [Fact]
    public void CreateMinimalSfdtFromText_HebrewText_RoundTripsToNormalizedText()
    {
        var input = "רונית נכנסה לחדר והביטה סביבה.\nאלון עקב אחריה בשתיקה.";

        var sfdt = SfdtConversionService.CreateMinimalSfdtFromText(input);
        var (_, wordCount) = _sfdt.GetTextFromSfdt(sfdt);
        var readText = AnalyzerReadText(sfdt);

        Assert.Equal(Expected(input), readText);
        Assert.True(wordCount > 0, $"Expected WordCount > 0, got {wordCount}");
        Assert.Contains("רונית נכנסה לחדר", readText);
        Assert.Contains("אלון עקב אחריה", readText);
    }

    [Fact]
    public async Task SplitScenesFromChapterAsync_ProducesScenesWithNonEmptySfdtText()
    {
        await using var db = NewDb();
        var svc = new SceneService(db, BuildHubContext());

        var bookId = Guid.NewGuid();
        var chapterId = Guid.NewGuid();

        // Two scene bodies (each >= MinSceneContentLength) separated by an explicit *** marker
        // so SceneAutoSplitRules produces at least two scenes.
        var scene1 = "The first scene opens on a quiet street where nothing yet seems out of place.";
        var scene2 = "In the second scene the storm finally breaks and the whole town is forced to react.";
        var chapterText = $"{scene1}\n\n***\n\n{scene2}";

        db.Books.Add(new Book { Id = bookId, Title = "Split Book" });
        db.Chapters.Add(new Chapter
        {
            Id = chapterId,
            BookId = bookId,
            Title = "Chapter One",
            ContentText = chapterText
        });
        await db.SaveChangesAsync();

        var created = await svc.SplitScenesFromChapterAsync(bookId, chapterId, CancellationToken.None);

        Assert.True(created.Count >= 2, $"Expected the *** marker to produce >= 2 scenes, got {created.Count}");

        foreach (var scene in created)
        {
            // GetTextFromSfdt must yield non-empty text, AND the analyzer's read path (after
            // stripping the trial banner) must still contain real content - not just the watermark.
            Assert.NotNull(scene.ContentSfdt);
            var (rawText, wordCount) = _sfdt.GetTextFromSfdt(scene.ContentSfdt!);
            Assert.False(string.IsNullOrWhiteSpace(rawText),
                $"Scene '{scene.Title}' produced empty text from GetTextFromSfdt - the analyzer would reject it.");
            Assert.True(wordCount > 0, $"Scene '{scene.Title}' produced WordCount {wordCount}");

            var analyzerText = SyncfusionWatermarkStripper.StripSyncfusionWatermark(rawText);
            Assert.False(string.IsNullOrWhiteSpace(analyzerText),
                $"Scene '{scene.Title}' had only the trial watermark and no real content for the analyzer.");
        }

        // The two source bodies landed in the produced scenes (read via the analyzer path).
        var allText = string.Join("\n",
            created.Select(s => SyncfusionWatermarkStripper.StripSyncfusionWatermark(_sfdt.GetTextFromSfdt(s.ContentSfdt!).PlainText)));
        Assert.Contains("first scene opens on a quiet street", allText);
        Assert.Contains("second scene the storm finally breaks", allText);
    }

    // ── Robustness / guard tests ──────────────────────────────────────────────────────────────

    [Fact]
    public void ConvertToSfdt_BodyEndingWithSectionPropertiesFooterRef_DoesNotThrow()
    {
        // Regression: Word's trailing body sectPr often carries footerReference rIds. Cloning that
        // into BuildMinimalDocx without the footer part made Syncfusion NRE and the import API
        // return "This document could not be parsed..." for otherwise-valid Hebrew manuscripts.
        var body = new System.Collections.Generic.List<DocumentFormat.OpenXml.OpenXmlElement>
        {
            new DocumentFormat.OpenXml.Wordprocessing.Paragraph(
                new DocumentFormat.OpenXml.Wordprocessing.Run(
                    new DocumentFormat.OpenXml.Wordprocessing.Text("אחרית דבר")
                    { Space = DocumentFormat.OpenXml.SpaceProcessingModeValues.Preserve })),
            new DocumentFormat.OpenXml.Wordprocessing.Paragraph(
                new DocumentFormat.OpenXml.Wordprocessing.Run(
                    new DocumentFormat.OpenXml.Wordprocessing.Text("פסקת סיום של הספר.")
                    { Space = DocumentFormat.OpenXml.SpaceProcessingModeValues.Preserve })),
            new DocumentFormat.OpenXml.Wordprocessing.SectionProperties(
                new DocumentFormat.OpenXml.Wordprocessing.FooterReference
                {
                    Type = DocumentFormat.OpenXml.Wordprocessing.HeaderFooterValues.Default,
                    Id = "rId11"
                },
                new DocumentFormat.OpenXml.Wordprocessing.PageSize { Width = 11906, Height = 16838 },
                new DocumentFormat.OpenXml.Wordprocessing.PageMargin
                {
                    Top = 1440, Right = 1800, Bottom = 907, Left = 1800
                })
        };

        var result = _sfdt.ConvertToSfdt(body);

        Assert.False(string.IsNullOrWhiteSpace(result.SfdtJson));
        Assert.True(result.WordCount > 0, $"Expected WordCount > 0, got {result.WordCount}");
        var analyzerText = SyncfusionWatermarkStripper.StripSyncfusionWatermark(result.PlainText);
        Assert.Contains("אחרית דבר", analyzerText);
        Assert.Contains("פסקת סיום", analyzerText);
    }

    [Fact]
    public void Import_FootnoteHoldingAHyperlink_StillConvertsWithItsText()
    {
        // The per-chapter package carries a note's content but not the relationship targets its links
        // and images point at, exactly as for the chapter body. A note with a link must still import.
        using var source = new System.IO.MemoryStream();
        using (var doc = DocumentFormat.OpenXml.Packaging.WordprocessingDocument.Create(
                   source, DocumentFormat.OpenXml.WordprocessingDocumentType.Document))
        {
            var main = doc.AddMainDocumentPart();
            main.Document = new DocumentFormat.OpenXml.Wordprocessing.Document(
                new DocumentFormat.OpenXml.Wordprocessing.Body(
                    new DocumentFormat.OpenXml.Wordprocessing.Paragraph(
                        new DocumentFormat.OpenXml.Wordprocessing.Run(
                            new DocumentFormat.OpenXml.Wordprocessing.Text("משפט עם הערה")),
                        new DocumentFormat.OpenXml.Wordprocessing.Run(
                            new DocumentFormat.OpenXml.Wordprocessing.FootnoteReference { Id = 1 }))));
            var notesPart = main.AddNewPart<DocumentFormat.OpenXml.Packaging.FootnotesPart>();
            var link = notesPart.AddHyperlinkRelationship(new System.Uri("https://example.org/source"), true);
            notesPart.Footnotes = new DocumentFormat.OpenXml.Wordprocessing.Footnotes(
                new DocumentFormat.OpenXml.Wordprocessing.Footnote(
                    new DocumentFormat.OpenXml.Wordprocessing.Paragraph(
                        new DocumentFormat.OpenXml.Wordprocessing.Run(
                            new DocumentFormat.OpenXml.Wordprocessing.Text("ראו ")
                            { Space = DocumentFormat.OpenXml.SpaceProcessingModeValues.Preserve }),
                        new DocumentFormat.OpenXml.Wordprocessing.Hyperlink(
                            new DocumentFormat.OpenXml.Wordprocessing.Run(
                                new DocumentFormat.OpenXml.Wordprocessing.Text("מקור מקוון")))
                        { Id = link.Id }))
                { Id = 1 });
        }
        source.Position = 0;

        var segment = Assert.Single(new DocxParserService().SplitIntoChapters(source));
        var result = _sfdt.ConvertToSfdt(segment.BodyElements, segment.Footnotes, segment.Endnotes);
        Assert.Contains("משפט עם הערה", SyncfusionWatermarkStripper.StripSyncfusionWatermark(result.PlainText));

        using var exported = new System.IO.MemoryStream(_sfdt.ConvertSfdtToDocx(result.SfdtJson, "he"));
        using var exportDoc = DocumentFormat.OpenXml.Packaging.WordprocessingDocument.Open(exported, false);
        var noteText = string.Concat(exportDoc.MainDocumentPart!.FootnotesPart!.Footnotes!
            .Descendants<DocumentFormat.OpenXml.Wordprocessing.Text>().Select(t => t.Text));
        Assert.Contains("מקור מקוון", noteText);
    }

    [Fact]
    public void Import_ChapterWithFootnoteReference_ConvertsAndKeepsTheFootnoteThroughExport()
    {
        // A body w:footnoteReference resolves against word/footnotes.xml, so the per-chapter package
        // must carry the source's notes part: without it Syncfusion throws on the reference and the
        // chapter cannot be imported. The footnote must also survive into the export.
        using var source = new System.IO.MemoryStream();
        using (var doc = DocumentFormat.OpenXml.Packaging.WordprocessingDocument.Create(
                   source, DocumentFormat.OpenXml.WordprocessingDocumentType.Document))
        {
            var main = doc.AddMainDocumentPart();
            main.Document = new DocumentFormat.OpenXml.Wordprocessing.Document(
                new DocumentFormat.OpenXml.Wordprocessing.Body(
                    HebrewParagraph("פרק 1"),
                    new DocumentFormat.OpenXml.Wordprocessing.Paragraph(
                        new DocumentFormat.OpenXml.Wordprocessing.Run(
                            new DocumentFormat.OpenXml.Wordprocessing.Text("משפט בגוף הפרק")),
                        new DocumentFormat.OpenXml.Wordprocessing.Run(
                            new DocumentFormat.OpenXml.Wordprocessing.FootnoteReference { Id = 1 }))));
            main.AddNewPart<DocumentFormat.OpenXml.Packaging.FootnotesPart>().Footnotes =
                new DocumentFormat.OpenXml.Wordprocessing.Footnotes(
                    new DocumentFormat.OpenXml.Wordprocessing.Footnote(
                        HebrewParagraph("הערת שוליים של המחברת"))
                    { Id = 1 });
        }
        source.Position = 0;

        var segment = Assert.Single(new DocxParserService().SplitIntoChapters(source));
        Assert.NotNull(segment.Footnotes);

        var result = _sfdt.ConvertToSfdt(segment.BodyElements, segment.Footnotes, segment.Endnotes);
        Assert.Contains("משפט בגוף הפרק", SyncfusionWatermarkStripper.StripSyncfusionWatermark(result.PlainText));

        using var exported = new System.IO.MemoryStream(_sfdt.ConvertSfdtToDocx(result.SfdtJson, "he"));
        using var exportDoc = DocumentFormat.OpenXml.Packaging.WordprocessingDocument.Open(exported, false);
        Assert.Single(exportDoc.MainDocumentPart!.Document.Body!
            .Descendants<DocumentFormat.OpenXml.Wordprocessing.FootnoteReference>());
        var noteText = string.Concat(exportDoc.MainDocumentPart.FootnotesPart!.Footnotes!
            .Descendants<DocumentFormat.OpenXml.Wordprocessing.Text>().Select(t => t.Text));
        Assert.Contains("הערת שוליים של המחברת", noteText);

        static DocumentFormat.OpenXml.Wordprocessing.Paragraph HebrewParagraph(string text) =>
            new(new DocumentFormat.OpenXml.Wordprocessing.Run(
                new DocumentFormat.OpenXml.Wordprocessing.Text(text)
                { Space = DocumentFormat.OpenXml.SpaceProcessingModeValues.Preserve }));
    }

    [Fact]
    public void Import_ChapterWithEndnoteReference_ConvertsAndKeepsTheEndnoteThroughExport()
    {
        // The endnotes part is carried like the footnotes part: a body w:endnoteReference must resolve
        // against it on import, and the endnote's text must survive into the chapter export.
        using var source = new System.IO.MemoryStream();
        using (var doc = DocumentFormat.OpenXml.Packaging.WordprocessingDocument.Create(
                   source, DocumentFormat.OpenXml.WordprocessingDocumentType.Document))
        {
            var main = doc.AddMainDocumentPart();
            main.Document = new DocumentFormat.OpenXml.Wordprocessing.Document(
                new DocumentFormat.OpenXml.Wordprocessing.Body(
                    HebrewParagraph("פרק 1"),
                    new DocumentFormat.OpenXml.Wordprocessing.Paragraph(
                        new DocumentFormat.OpenXml.Wordprocessing.Run(
                            new DocumentFormat.OpenXml.Wordprocessing.Text("משפט בגוף הפרק")),
                        new DocumentFormat.OpenXml.Wordprocessing.Run(
                            new DocumentFormat.OpenXml.Wordprocessing.EndnoteReference { Id = 1 }))));
            main.AddNewPart<DocumentFormat.OpenXml.Packaging.EndnotesPart>().Endnotes =
                new DocumentFormat.OpenXml.Wordprocessing.Endnotes(
                    new DocumentFormat.OpenXml.Wordprocessing.Endnote(
                        new DocumentFormat.OpenXml.Wordprocessing.Paragraph(
                            new DocumentFormat.OpenXml.Wordprocessing.Run(
                                new DocumentFormat.OpenXml.Wordprocessing.SeparatorMark())))
                    { Type = DocumentFormat.OpenXml.Wordprocessing.FootnoteEndnoteValues.Separator, Id = -1 },
                    new DocumentFormat.OpenXml.Wordprocessing.Endnote(
                        new DocumentFormat.OpenXml.Wordprocessing.Paragraph(
                            new DocumentFormat.OpenXml.Wordprocessing.Run(
                                new DocumentFormat.OpenXml.Wordprocessing.ContinuationSeparatorMark())))
                    { Type = DocumentFormat.OpenXml.Wordprocessing.FootnoteEndnoteValues.ContinuationSeparator, Id = 0 },
                    new DocumentFormat.OpenXml.Wordprocessing.Endnote(
                        HebrewParagraph("הערת סיום של המחברת"))
                    { Id = 1 });
        }
        source.Position = 0;

        var segment = Assert.Single(new DocxParserService().SplitIntoChapters(source));
        Assert.NotNull(segment.Endnotes);

        var result = _sfdt.ConvertToSfdt(segment.BodyElements, segment.Footnotes, segment.Endnotes);
        Assert.Contains("משפט בגוף הפרק", SyncfusionWatermarkStripper.StripSyncfusionWatermark(result.PlainText));

        using var exported = new System.IO.MemoryStream(_sfdt.ConvertSfdtToDocx(result.SfdtJson, "he"));
        using var exportDoc = DocumentFormat.OpenXml.Packaging.WordprocessingDocument.Open(exported, false);
        Assert.Single(exportDoc.MainDocumentPart!.Document.Body!
            .Descendants<DocumentFormat.OpenXml.Wordprocessing.EndnoteReference>());
        var noteText = string.Concat(exportDoc.MainDocumentPart.EndnotesPart!.Endnotes!
            .Descendants<DocumentFormat.OpenXml.Wordprocessing.Text>().Select(t => t.Text));
        Assert.Contains("הערת סיום של המחברת", noteText);

        static DocumentFormat.OpenXml.Wordprocessing.Paragraph HebrewParagraph(string text) =>
            new(new DocumentFormat.OpenXml.Wordprocessing.Run(
                new DocumentFormat.OpenXml.Wordprocessing.Text(text)
                { Space = DocumentFormat.OpenXml.SpaceProcessingModeValues.Preserve }));
    }

    [Fact]
    public void Import_TwoChaptersWithTheirOwnFootnotes_EachChapterExportsOnlyItsOwnNote()
    {
        // Both chapters are handed the source's whole footnotes part, and each chapter's export must hold its
        // own note and no other.
        using var source = new System.IO.MemoryStream();
        using (var doc = DocumentFormat.OpenXml.Packaging.WordprocessingDocument.Create(
                   source, DocumentFormat.OpenXml.WordprocessingDocumentType.Document))
        {
            var main = doc.AddMainDocumentPart();
            main.Document = new DocumentFormat.OpenXml.Wordprocessing.Document(
                new DocumentFormat.OpenXml.Wordprocessing.Body(
                    HebrewParagraph("פרק 1"),
                    ReferencingParagraph("משפט בפרק הראשון", 1),
                    HebrewParagraph("פרק 2"),
                    ReferencingParagraph("משפט בפרק השני", 2)));
            main.AddNewPart<DocumentFormat.OpenXml.Packaging.FootnotesPart>().Footnotes =
                new DocumentFormat.OpenXml.Wordprocessing.Footnotes(
                    new DocumentFormat.OpenXml.Wordprocessing.Footnote(
                        HebrewParagraph("הערה ראשונה של פרק אחד"))
                    { Id = 1 },
                    new DocumentFormat.OpenXml.Wordprocessing.Footnote(
                        HebrewParagraph("הערה שנייה של פרק שניים"))
                    { Id = 2 });
        }
        source.Position = 0;

        var segments = new DocxParserService().SplitIntoChapters(source);
        Assert.Equal(2, segments.Count);

        var expected = new[] { ("הערה ראשונה של פרק אחד", "הערה שנייה של פרק שניים"),
                               ("הערה שנייה של פרק שניים", "הערה ראשונה של פרק אחד") };
        for (var i = 0; i < segments.Count; i++)
        {
            var segment = segments[i];
            var result = _sfdt.ConvertToSfdt(segment.BodyElements, segment.Footnotes, segment.Endnotes);
            using var exported = new System.IO.MemoryStream(_sfdt.ConvertSfdtToDocx(result.SfdtJson, "he"));
            using var exportDoc = DocumentFormat.OpenXml.Packaging.WordprocessingDocument.Open(exported, false);
            var noteText = string.Concat(exportDoc.MainDocumentPart!.FootnotesPart!.Footnotes!
                .Descendants<DocumentFormat.OpenXml.Wordprocessing.Text>().Select(t => t.Text));
            Assert.Contains(expected[i].Item1, noteText);
            Assert.DoesNotContain(expected[i].Item2, noteText);
        }

        static DocumentFormat.OpenXml.Wordprocessing.Paragraph HebrewParagraph(string text) =>
            new(new DocumentFormat.OpenXml.Wordprocessing.Run(
                new DocumentFormat.OpenXml.Wordprocessing.Text(text)
                { Space = DocumentFormat.OpenXml.SpaceProcessingModeValues.Preserve }));

        static DocumentFormat.OpenXml.Wordprocessing.Paragraph ReferencingParagraph(string text, int noteId) =>
            new(new DocumentFormat.OpenXml.Wordprocessing.Run(
                    new DocumentFormat.OpenXml.Wordprocessing.Text(text)),
                new DocumentFormat.OpenXml.Wordprocessing.Run(
                    new DocumentFormat.OpenXml.Wordprocessing.FootnoteReference { Id = noteId }));
    }

    // A chapter's server text must equal the client's walk of the same SFDT, which reads no note text.
    private const string TextBeforeNote = "המילה שלפני";
    private const string TextAfterNote = " ממשיכה את אותו משפט עד סופו.";
    private const string FootnoteText = "פירושמיוחד להערת השוליים";
    private const string EndnoteText = "פירושנוסף להערת הסיום";

    [Fact]
    public void Import_FootnoteInMidSentence_PreviewAndStoredTextHoldOnlyTheBodySentence()
    {
        var body = SentenceWithReference(new W.FootnoteReference { Id = 1 });

        var result = _sfdt.ConvertToSfdt(body, FootnotesWith(FootnoteText), null);

        AssertTextIsTheBodySentenceOnly(result, FootnoteText);
        AssertExportStillHolds<W.FootnoteReference>(result.SfdtJson);
    }

    [Fact]
    public void Import_EndnoteInMidSentence_PreviewAndStoredTextHoldOnlyTheBodySentence()
    {
        var body = SentenceWithReference(new W.EndnoteReference { Id = 1 });

        var result = _sfdt.ConvertToSfdt(body, null, EndnotesWith(EndnoteText));

        AssertTextIsTheBodySentenceOnly(result, EndnoteText);
        AssertExportStillHolds<W.EndnoteReference>(result.SfdtJson);
    }

    [Fact]
    public void Import_FootnoteInsideATableCell_PreviewAndStoredTextHoldOnlyTheBodySentence()
    {
        var sentence = SentenceWithReference(new W.FootnoteReference { Id = 1 }).Single();
        var body = new System.Collections.Generic.List<DocumentFormat.OpenXml.OpenXmlElement>
        {
            new W.Table(new W.TableRow(new W.TableCell(sentence)))
        };

        var result = _sfdt.ConvertToSfdt(body, FootnotesWith(FootnoteText), null);

        AssertTextIsTheBodySentenceOnly(result, FootnoteText);
    }

    [Fact]
    public void Import_FootnoteInsideAnInlineContentControl_PreviewAndStoredTextHoldOnlyTheBodySentence()
    {
        var body = new System.Collections.Generic.List<DocumentFormat.OpenXml.OpenXmlElement>
        {
            new W.Paragraph(
                new W.Run(new W.Text(TextBeforeNote)),
                new W.SdtRun(new W.SdtProperties(new W.SdtId { Val = 1 }),
                    new W.SdtContentRun(new W.Run(new W.FootnoteReference { Id = 1 }))),
                new W.Run(new W.Text(TextAfterNote) { Space = DocumentFormat.OpenXml.SpaceProcessingModeValues.Preserve }))
        };

        var result = _sfdt.ConvertToSfdt(body, FootnotesWith(FootnoteText), null);

        AssertTextIsTheBodySentenceOnly(result, FootnoteText);
    }

    [Fact]
    public void Import_ChapterWithAFootnoteAndAnEndnote_WordCountExcludesTheNoteWords()
    {
        var withNotes = new System.Collections.Generic.List<DocumentFormat.OpenXml.OpenXmlElement>
        {
            new W.Paragraph(
                new W.Run(new W.Text(TextBeforeNote)),
                new W.Run(new W.FootnoteReference { Id = 1 }),
                new W.Run(new W.Text(TextAfterNote) { Space = DocumentFormat.OpenXml.SpaceProcessingModeValues.Preserve }),
                new W.Run(new W.EndnoteReference { Id = 1 }))
        };
        var withoutNotes = SentenceWithReference(reference: null);

        var noted = _sfdt.ConvertToSfdt(withNotes, FootnotesWith(FootnoteText), EndnotesWith(EndnoteText));
        var plain = _sfdt.ConvertToSfdt(withoutNotes);

        // The trial banner's words are in both counts, so the same body must give the same count.
        Assert.Equal(plain.WordCount, noted.WordCount);
        Assert.Equal(_sfdt.GetTextFromSfdt(plain.SfdtJson).WordCount, _sfdt.GetTextFromSfdt(noted.SfdtJson).WordCount);
    }

    [Fact]
    public void Import_ChapterWithoutNotes_TextIsExactlyWhatGetTextGives()
    {
        var body = new System.Collections.Generic.List<DocumentFormat.OpenXml.OpenXmlElement>
        {
            new W.Paragraph(new W.Run(new W.Text("פרק בלי הערות בכלל."))),
            new W.Paragraph(),
            new W.Paragraph(
                new W.Run(new W.Text("שורה שנייה, ")
                { Space = DocumentFormat.OpenXml.SpaceProcessingModeValues.Preserve }),
                new W.Run(new W.Text("in two runs."))),
            new W.Table(new W.TableRow(
                new W.TableCell(new W.Paragraph(new W.Run(new W.Text("תא ראשון")))),
                new W.TableCell(new W.Paragraph(new W.Run(new W.Text("תא שני")))))),
        };

        var result = _sfdt.ConvertToSfdt(body);

        string previewBefore;
        using (var docx = new System.IO.MemoryStream())
        {
            using (var doc = DocumentFormat.OpenXml.Packaging.WordprocessingDocument.Create(
                       docx, DocumentFormat.OpenXml.WordprocessingDocumentType.Document))
            {
                doc.AddMainDocumentPart().Document = new W.Document(
                    new W.Body(body.Select(e => e.CloneNode(true))));
            }
            docx.Position = 0;
            using var docIo = new Syncfusion.DocIO.DLS.WordDocument(docx, Syncfusion.DocIO.FormatType.Docx);
            previewBefore = docIo.GetText().Trim();
        }
        Assert.Equal(previewBefore, result.PlainText);

        string storedBefore;
        using (var docIo = Syncfusion.EJ2.DocumentEditor.WordDocument.Save(result.SfdtJson))
        {
            storedBefore = TextNormalization.NormalizeTextForStorage(docIo.GetText().Trim());
        }
        var stored = _sfdt.GetTextFromSfdt(result.SfdtJson);
        Assert.Equal(storedBefore, stored.PlainText);
        Assert.Equal(storedBefore.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length, stored.WordCount);
    }

    private void AssertTextIsTheBodySentenceOnly(SfdtConversionResult result, string noteText)
    {
        var preview = SyncfusionWatermarkStripper.StripSyncfusionWatermark(result.PlainText);
        var stored = AnalyzerReadText(result.SfdtJson);

        // The stripper keeps one '\n' per line break, so equality also rules out a break inside the sentence.
        Assert.Equal(TextBeforeNote + TextAfterNote, preview);
        Assert.Equal(preview, stored);
        Assert.DoesNotContain(noteText.Split(' ')[0], result.PlainText, StringComparison.Ordinal);
    }

    private void AssertExportStillHolds<TReference>(string sfdtJson)
        where TReference : DocumentFormat.OpenXml.OpenXmlElement
    {
        using var exported = new System.IO.MemoryStream(_sfdt.ConvertSfdtToDocx(sfdtJson, "he"));
        using var exportDoc = DocumentFormat.OpenXml.Packaging.WordprocessingDocument.Open(exported, false);
        Assert.Single(exportDoc.MainDocumentPart!.Document.Body!.Descendants<TReference>());
    }

    /// <summary>One paragraph: <see cref="TextBeforeNote"/>, the reference (if any), <see cref="TextAfterNote"/>.</summary>
    private static System.Collections.Generic.List<DocumentFormat.OpenXml.OpenXmlElement> SentenceWithReference(
        DocumentFormat.OpenXml.OpenXmlElement? reference)
    {
        var paragraph = new W.Paragraph(new W.Run(new W.Text(TextBeforeNote)));
        if (reference != null) paragraph.Append(new W.Run(reference));
        paragraph.Append(new W.Run(new W.Text(TextAfterNote) { Space = DocumentFormat.OpenXml.SpaceProcessingModeValues.Preserve }));
        return new System.Collections.Generic.List<DocumentFormat.OpenXml.OpenXmlElement> { paragraph };
    }

    private static W.Footnotes FootnotesWith(string text) => new(
        new W.Footnote(new W.Paragraph(new W.Run(new W.SeparatorMark())))
        { Type = W.FootnoteEndnoteValues.Separator, Id = -1 },
        new W.Footnote(new W.Paragraph(new W.Run(new W.ContinuationSeparatorMark())))
        { Type = W.FootnoteEndnoteValues.ContinuationSeparator, Id = 0 },
        new W.Footnote(new W.Paragraph(new W.Run(new W.Text(text)))) { Id = 1 });

    private static W.Endnotes EndnotesWith(string text) => new(
        new W.Endnote(new W.Paragraph(new W.Run(new W.SeparatorMark())))
        { Type = W.FootnoteEndnoteValues.Separator, Id = -1 },
        new W.Endnote(new W.Paragraph(new W.Run(new W.ContinuationSeparatorMark())))
        { Type = W.FootnoteEndnoteValues.ContinuationSeparator, Id = 0 },
        new W.Endnote(new W.Paragraph(new W.Run(new W.Text(text)))) { Id = 1 });

    [Fact]
    public void CreateMinimalSfdtFromText_ControlCharInInput_DoesNotThrow_AndReturnsNonEmptySfdt()
    {
        // A raw STX (0x02) control character is invalid in XML 1.0 and will cause OpenXml /
        // Syncfusion to throw if not stripped.  The method must sanitize and return valid SFDT.
        var input = "Normal text\x02with a control char.";

        var sfdt = SfdtConversionService.CreateMinimalSfdtFromText(input);

        Assert.NotNull(sfdt);
        Assert.False(string.IsNullOrWhiteSpace(sfdt), "Expected a non-empty SFDT string.");
        // Must be parseable JSON (either the full round-trip or the empty-blocks fallback).
        Assert.True(sfdt.StartsWith("{") && sfdt.EndsWith("}"), $"SFDT does not look like JSON: {sfdt}");
    }

    [Fact]
    public void CreateMinimalSfdtFromText_MultipleControlChars_DoesNotThrow_AndReturnsNonEmptySfdt()
    {
        // Mix of several illegal XML control characters alongside normal (and Hebrew) text.
        var input = "\x01Hello\x0Bworld\x0C – \x1Fשלום\x00.";

        var sfdt = SfdtConversionService.CreateMinimalSfdtFromText(input);

        Assert.NotNull(sfdt);
        Assert.False(string.IsNullOrWhiteSpace(sfdt));
        Assert.True(sfdt.StartsWith("{") && sfdt.EndsWith("}"), $"SFDT does not look like JSON: {sfdt}");
    }

    [Fact]
    public async Task SplitScenesFromChapterAsync_ChapterWithControlChar_DoesNotThrow_AndReturnsBothScenes()
    {
        await using var db = NewDb();
        var svc = new SceneService(db, BuildHubContext());

        var bookId = Guid.NewGuid();
        var chapterId = Guid.NewGuid();

        // Embed a raw STX control char inside the chapter text to simulate corrupted source data.
        var scene1 = "The first scene opens on a quiet street\x02where nothing seems out of place.";
        var scene2 = "In the second scene the storm finally breaks\x02and the town reacts.";
        var chapterText = $"{scene1}\n\n***\n\n{scene2}";

        db.Books.Add(new Book { Id = bookId, Title = "Control Char Book" });
        db.Chapters.Add(new Chapter
        {
            Id = chapterId,
            BookId = bookId,
            Title = "Chapter With Bad Chars",
            ContentText = chapterText
        });
        await db.SaveChangesAsync();

        // Must not throw.
        var created = await svc.SplitScenesFromChapterAsync(bookId, chapterId, CancellationToken.None);

        Assert.True(created.Count >= 2, $"Expected >= 2 scenes, got {created.Count}");
        foreach (var scene in created)
        {
            Assert.NotNull(scene.ContentSfdt);
            // SFDT must be valid JSON-shaped output (not a raw exception message).
            Assert.True(scene.ContentSfdt!.StartsWith("{") && scene.ContentSfdt.EndsWith("}"),
                $"Scene '{scene.Title}' ContentSfdt does not look like JSON: {scene.ContentSfdt}");
        }
    }

    private static AppDbContext NewDb()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new AppDbContext(options);
    }

    private static IHubContext<BookSyncHub> BuildHubContext()
    {
        var clientProxy = new Mock<IClientProxy>();
        // SignalR's SendAsync(...) is an extension method over SendCoreAsync; mock the core
        // method to return a completed task so the hub broadcast inside the service does not NPE.
        clientProxy
            .Setup(p => p.SendCoreAsync(It.IsAny<string>(), It.IsAny<object?[]>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var clients = new Mock<IHubClients>();
        clients.Setup(c => c.Group(It.IsAny<string>())).Returns(clientProxy.Object);

        var hubContext = new Mock<IHubContext<BookSyncHub>>();
        hubContext.SetupGet(h => h.Clients).Returns(clients.Object);
        return hubContext.Object;
    }
}
