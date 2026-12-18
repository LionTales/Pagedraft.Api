using System.Collections.Generic;
using System.Linq;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using Pagedraft.Api.Services;
using Xunit;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace Pagedraft.Api.Tests;

/// <summary>
/// Every chapter of an import shares the source's one footnotes part and one endnotes part. Each chapter's
/// package must carry only the separator notes and the notes its own body references, so the work per
/// chapter follows the chapter's notes and not the whole book's, while each chapter still exports its notes.
/// </summary>
public class ImportNotesPackageTests
{
    private const int Chapters = 60;
    private const int FootnotesPerChapter = 10;
    private const int EndnotesPerChapter = 2;
    private static readonly long[] SeparatorIds = { -1, 0 };

    private readonly SfdtConversionService _sfdt = new();

    [Fact]
    public void Import_SixtyChaptersSharingOneNotesPart_EachPackageCarriesOnlyTheSeparatorsAndItsOwnNotes()
    {
        var segments = SplitBook();
        Assert.Equal(Chapters, segments.Count);
        Assert.Equal(Chapters * FootnotesPerChapter + SeparatorIds.Length,
            segments[0].Footnotes!.Elements<W.Footnote>().Count());

        var footnotesPlaced = 0;
        var endnotesPlaced = 0;
        for (var chapter = 0; chapter < Chapters; chapter++)
        {
            var segment = segments[chapter];
            using var package = SfdtConversionService.BuildMinimalDocx(segment.BodyElements, segment.Footnotes, segment.Endnotes);
            package.Position = 0;
            using var doc = WordprocessingDocument.Open(package, false);

            var footnotes = doc.MainDocumentPart!.FootnotesPart!.Footnotes!.Elements<W.Footnote>().ToList();
            var endnotes = doc.MainDocumentPart.EndnotesPart!.Endnotes!.Elements<W.Endnote>().ToList();
            Assert.Equal(SeparatorIds.Concat(FootnoteIds(chapter)), footnotes.Select(n => n.Id!.Value));
            Assert.Equal(SeparatorIds.Concat(EndnoteIds(chapter)), endnotes.Select(n => n.Id!.Value));
            Assert.Equal(W.FootnoteEndnoteValues.Separator, footnotes[0].Type!.Value);
            Assert.Equal(W.FootnoteEndnoteValues.ContinuationSeparator, endnotes[1].Type!.Value);

            footnotesPlaced += footnotes.Count;
            endnotesPlaced += endnotes.Count;
        }

        // A copy of the whole part per chapter would place Chapters * (Chapters * FootnotesPerChapter + 2) footnotes.
        Assert.Equal(Chapters * (FootnotesPerChapter + SeparatorIds.Length), footnotesPlaced);
        Assert.Equal(Chapters * (EndnotesPerChapter + SeparatorIds.Length), endnotesPlaced);
    }

    [Fact]
    public void Import_SixtyChaptersSharingOneNotesPart_EveryChapterExportHoldsExactlyItsOwnNotes()
    {
        var segments = SplitBook();

        for (var chapter = 0; chapter < Chapters; chapter++)
        {
            var segment = segments[chapter];
            var result = _sfdt.ConvertToSfdt(segment.BodyElements, segment.Footnotes, segment.Endnotes);
            using var exported = new System.IO.MemoryStream(_sfdt.ConvertSfdtToDocx(result.SfdtJson, "he"));
            using var exportDoc = WordprocessingDocument.Open(exported, false);
            var main = exportDoc.MainDocumentPart!;

            Assert.Equal(FootnoteIds(chapter).Select(FootnoteText),
                main.FootnotesPart!.Footnotes!.Elements<W.Footnote>().Where(IsAuthorNote).Select(n => n.InnerText.Trim()));
            Assert.Equal(EndnoteIds(chapter).Select(EndnoteText),
                main.EndnotesPart!.Endnotes!.Elements<W.Endnote>().Where(IsAuthorNote).Select(n => n.InnerText.Trim()));
            Assert.Equal(FootnotesPerChapter, main.Document!.Body!.Descendants<W.FootnoteReference>().Count());
            Assert.Equal(EndnotesPerChapter, main.Document!.Body!.Descendants<W.EndnoteReference>().Count());
        }
    }

    [Fact]
    public void BuildMinimalDocx_ReferencesInsideATableCellAndAContentControl_KeepTheirNotes()
    {
        var body = new List<OpenXmlElement>
        {
            new W.Table(new W.TableRow(new W.TableCell(
                new W.Paragraph(new W.Run(new W.Text("בתא")), new W.Run(new W.FootnoteReference { Id = 2 }))))),
            new W.Paragraph(
                new W.Run(new W.Text("בתוך בקר תוכן")),
                new W.SdtRun(new W.SdtProperties(new W.SdtId { Val = 1 }),
                    new W.SdtContentRun(new W.Run(new W.EndnoteReference { Id = 3 })))),
        };
        var footnotes = new W.Footnotes(Separators<W.Footnote>().Concat(
            new[] { 1L, 2L, 3L }.Select(id => new W.Footnote(Paragraph(FootnoteText(id))) { Id = id })));
        var endnotes = new W.Endnotes(Separators<W.Endnote>().Concat(
            new[] { 1L, 2L, 3L }.Select(id => new W.Endnote(Paragraph(EndnoteText(id))) { Id = id })));

        using var package = SfdtConversionService.BuildMinimalDocx(body, footnotes, endnotes);
        package.Position = 0;
        using var doc = WordprocessingDocument.Open(package, false);

        Assert.Equal(new[] { -1L, 0L, 2L },
            doc.MainDocumentPart!.FootnotesPart!.Footnotes!.Elements<W.Footnote>().Select(n => n.Id!.Value));
        Assert.Equal(new[] { -1L, 0L, 3L },
            doc.MainDocumentPart.EndnotesPart!.Endnotes!.Elements<W.Endnote>().Select(n => n.Id!.Value));
    }

    [Theory]
    [InlineData(1L, new[] { 7L, 8L, 1L })]
    [InlineData(0L, new[] { 7L, 8L, 0L })]
    public void BuildMinimalDocx_SeparatorsAreKnownByTypeNotById(long referencedId, long[] expectedIds)
    {
        // Separators with positive ids stay in every package because of their type; a normal note with id 0
        // stays only in the chapter that references it.
        var body = new List<OpenXmlElement>
        {
            new W.Paragraph(new W.Run(new W.Text("משפט")), new W.Run(new W.FootnoteReference { Id = referencedId })),
        };
        var separator = new W.Footnote(new W.Paragraph(new W.Run(new W.SeparatorMark())))
            { Type = W.FootnoteEndnoteValues.Separator, Id = 7 };
        var continuation = new W.Footnote(new W.Paragraph(new W.Run(new W.ContinuationSeparatorMark())))
            { Type = W.FootnoteEndnoteValues.ContinuationSeparator, Id = 8 };
        var footnotes = new W.Footnotes(
            separator,
            continuation,
            new W.Footnote(Paragraph(FootnoteText(0))) { Id = 0 },
            new W.Footnote(Paragraph(FootnoteText(1))) { Id = 1 });

        using var package = SfdtConversionService.BuildMinimalDocx(body, footnotes, null);
        package.Position = 0;
        using var doc = WordprocessingDocument.Open(package, false);

        Assert.Equal(expectedIds,
            doc.MainDocumentPart!.FootnotesPart!.Footnotes!.Elements<W.Footnote>().Select(n => n.Id!.Value));
    }

    [Fact]
    public void Import_ReferenceInsideASmartTag_KeepsItsNoteAndImports()
    {
        // The SDK loads w:smartTag and the runs inside it as unknown elements, so this reference is not a
        // typed FootnoteReference; its note must still reach the chapter's package.
        const string mainXml =
            "<w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"><w:body>"
            + "<w:p><w:r><w:t>פרק 1</w:t></w:r></w:p>"
            + "<w:p><w:smartTag w:uri=\"urn:schemas-microsoft-com:office:smarttags\" w:element=\"place\">"
            + "<w:r><w:t>A</w:t></w:r><w:r><w:footnoteReference w:id=\"1\"/></w:r></w:smartTag>"
            + "<w:r><w:t xml:space=\"preserve\"> B</w:t></w:r></w:p>"
            + "</w:body></w:document>";
        var source = new System.IO.MemoryStream();
        using (var doc = WordprocessingDocument.Create(source, WordprocessingDocumentType.Document))
        {
            var main = doc.AddMainDocumentPart();
            main.Document = new W.Document(new W.Body());
            main.AddNewPart<FootnotesPart>().Footnotes = new W.Footnotes(Separators<W.Footnote>().Concat(
                new[] { 1L, 2L }.Select(id => new W.Footnote(Paragraph(FootnoteText(id))) { Id = id })));
            main.Document.Save();
            using var xml = new System.IO.MemoryStream(System.Text.Encoding.UTF8.GetBytes(mainXml));
            main.FeedData(xml);
        }
        source.Position = 0;
        var segment = Assert.Single(new DocxParserService().SplitIntoChapters(source));

        using (var package = SfdtConversionService.BuildMinimalDocx(segment.BodyElements, segment.Footnotes, segment.Endnotes))
        {
            package.Position = 0;
            using var doc = WordprocessingDocument.Open(package, false);
            Assert.Equal(new[] { -1L, 0L, 1L },
                doc.MainDocumentPart!.FootnotesPart!.Footnotes!.Elements<W.Footnote>().Select(n => n.Id!.Value));
        }

        var result = _sfdt.ConvertToSfdt(segment.BodyElements, segment.Footnotes, segment.Endnotes);
        using var exported = new System.IO.MemoryStream(_sfdt.ConvertSfdtToDocx(result.SfdtJson, "he"));
        using var exportDoc = WordprocessingDocument.Open(exported, false);
        var exportMain = exportDoc.MainDocumentPart!;
        Assert.Single(exportMain.Document!.Body!.Descendants<W.FootnoteReference>());
        Assert.Equal(new[] { FootnoteText(1) },
            exportMain.FootnotesPart!.Footnotes!.Elements<W.Footnote>().Where(IsAuthorNote).Select(n => n.InnerText.Trim()));
    }

    private static List<RawChapterSegment> SplitBook()
    {
        var source = new System.IO.MemoryStream();
        using (var doc = WordprocessingDocument.Create(source, WordprocessingDocumentType.Document))
        {
            var body = new W.Body();
            for (var chapter = 0; chapter < Chapters; chapter++)
            {
                body.Append(Paragraph($"פרק {chapter + 1}"));
                foreach (var id in FootnoteIds(chapter))
                    body.Append(new W.Paragraph(new W.Run(new W.Text($"משפט {id}")), new W.Run(new W.FootnoteReference { Id = id })));
                foreach (var id in EndnoteIds(chapter))
                    body.Append(new W.Paragraph(new W.Run(new W.Text($"סיום {id}")), new W.Run(new W.EndnoteReference { Id = id })));
            }

            var main = doc.AddMainDocumentPart();
            main.Document = new W.Document(body);
            main.AddNewPart<FootnotesPart>().Footnotes = new W.Footnotes(Separators<W.Footnote>().Concat(
                Enumerable.Range(0, Chapters).SelectMany(FootnoteIds)
                    .Select(id => new W.Footnote(Paragraph(FootnoteText(id))) { Id = id })));
            main.AddNewPart<EndnotesPart>().Endnotes = new W.Endnotes(Separators<W.Endnote>().Concat(
                Enumerable.Range(0, Chapters).SelectMany(EndnoteIds)
                    .Select(id => new W.Endnote(Paragraph(EndnoteText(id))) { Id = id })));
        }
        source.Position = 0;
        return new DocxParserService().SplitIntoChapters(source);
    }

    private static IEnumerable<long> FootnoteIds(int chapter)
        => Enumerable.Range(1 + chapter * FootnotesPerChapter, FootnotesPerChapter).Select(i => (long)i);

    private static IEnumerable<long> EndnoteIds(int chapter)
        => Enumerable.Range(1 + chapter * EndnotesPerChapter, EndnotesPerChapter).Select(i => (long)i);

    private static string FootnoteText(long id) => $"הערת שוליים {id}";

    private static string EndnoteText(long id) => $"הערת סיום {id}";

    private static bool IsAuthorNote(W.FootnoteEndnoteType note)
        => note.Type == null || note.Type.Value == W.FootnoteEndnoteValues.Normal;

    private static IEnumerable<OpenXmlElement> Separators<TNote>() where TNote : W.FootnoteEndnoteType, new()
    {
        var separator = new TNote { Type = W.FootnoteEndnoteValues.Separator, Id = -1 };
        separator.AppendChild(new W.Paragraph(new W.Run(new W.SeparatorMark())));
        var continuation = new TNote { Type = W.FootnoteEndnoteValues.ContinuationSeparator, Id = 0 };
        continuation.AppendChild(new W.Paragraph(new W.Run(new W.ContinuationSeparatorMark())));
        return new OpenXmlElement[] { separator, continuation };
    }

    private static W.Paragraph Paragraph(string text)
        => new(new W.Run(new W.Text(text) { Space = SpaceProcessingModeValues.Preserve }));
}
