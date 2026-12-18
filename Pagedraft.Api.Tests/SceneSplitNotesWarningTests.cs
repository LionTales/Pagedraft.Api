using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Moq;
using Pagedraft.Api.Controllers;
using Pagedraft.Api.Data;
using Pagedraft.Api.Hubs;
using Pagedraft.Api.Models;
using Pagedraft.Api.Models.Dtos;
using Pagedraft.Api.Services;
using Xunit;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace Pagedraft.Api.Tests;

public class SceneSplitNotesWarningTests
{
    private readonly SfdtConversionService _sfdt = new();

    [Fact]
    public void CountNotes_CountsFootnotesAndEndnotes_AndIsZeroForAnEmptyOrUnreadableSfdt()
    {
        Assert.Equal(3, SfdtConversionService.CountNotes(ChapterSfdt(footnotes: 2, endnotes: 1)));
        Assert.Equal(0, SfdtConversionService.CountNotes(ChapterSfdt(footnotes: 0, endnotes: 0)));
        Assert.Equal(0, SfdtConversionService.CountNotes("{}"));
        Assert.Equal(0, SfdtConversionService.CountNotes(null));
        Assert.Equal(0, SfdtConversionService.CountNotes("not sfdt"));
    }

    /// <summary>
    /// A saved chapter holds the editor's <c>serialize()</c> output, not the import's: the fixture is the import SFDT of
    /// <see cref="ChapterSfdt"/> with one footnote and one endnote, opened in the client DocumentEditor, serialized and
    /// passed through the save's highlight strip. It is optimized SFDT, each note an inline with <c>fnt</c> 0 or 1.
    /// </summary>
    [Fact]
    public void CountNotes_CountsTheNotesOfAnEditorSerializedSfdt()
    {
        var sfdt = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "TestData", "editor-serialized-notes.sfdt.json"));
        Assert.Contains("\"optimizeSfdt\":true", sfdt);

        Assert.Equal(2, SfdtConversionService.CountNotes(sfdt));
    }

    [Fact]
    public async Task Split_ChapterWithNotes_WithoutAcceptance_ChangesNothingAndReportsTheCount()
    {
        await using var db = NewDb();
        var (bookId, chapterId, existingSceneId) = await SeedChapterAsync(db, footnotes: 1, endnotes: 1);
        var service = new SceneService(db, BuildHubContext());

        var ex = await Assert.ThrowsAsync<SceneSplitWouldDropNotesException>(
            () => service.SplitScenesFromChapterAsync(bookId, chapterId, acceptNotesLoss: false));

        Assert.Equal(2, ex.NoteCount);
        var scenes = await db.Scenes.Where(s => s.ChapterId == chapterId).ToListAsync();
        Assert.Equal(new[] { existingSceneId }, scenes.Select(s => s.Id));
    }

    [Fact]
    public async Task Split_ChapterWithNotes_WithAcceptance_SplitsIntoScenes()
    {
        await using var db = NewDb();
        var (bookId, chapterId, existingSceneId) = await SeedChapterAsync(db, footnotes: 1, endnotes: 0);
        var service = new SceneService(db, BuildHubContext());

        var created = await service.SplitScenesFromChapterAsync(bookId, chapterId, acceptNotesLoss: true);

        Assert.Equal(2, created.Count);
        Assert.DoesNotContain(created, s => s.Id == existingSceneId);
    }

    [Fact]
    public async Task Split_ChapterWithoutNotes_SplitsWithoutAcceptance()
    {
        await using var db = NewDb();
        var (bookId, chapterId, _) = await SeedChapterAsync(db, footnotes: 0, endnotes: 0);
        var service = new SceneService(db, BuildHubContext());

        var created = await service.SplitScenesFromChapterAsync(bookId, chapterId);

        Assert.Equal(2, created.Count);
    }

    [Fact]
    public async Task Split_UnreadableSfdtNextToText_SplitsWithoutAskingAndLogsTheParseFailure()
    {
        await using var db = NewDb();
        var (bookId, chapterId, _) = await SeedChapterAsync(db, footnotes: 1, endnotes: 0);
        var chapter = await db.Chapters.SingleAsync(c => c.Id == chapterId);
        Assert.False(string.IsNullOrWhiteSpace(chapter.ContentText));
        chapter.ContentSfdt = UnreadableSfdt;
        await db.SaveChangesAsync();
        var logger = new CapturingLogger<SceneService>();
        var service = new SceneService(db, BuildHubContext(), logger);

        var created = await service.SplitScenesFromChapterAsync(bookId, chapterId, acceptNotesLoss: false);

        Assert.Equal(2, created.Count);
        var warning = Assert.Single(logger.At(LogLevel.Warning));
        Assert.Contains("CountNotes failed to parse SFDT", warning);
        Assert.Contains("JSON object", warning);
        Assert.DoesNotContain(ManuscriptSentence, warning);
    }

    /// <summary>
    /// Every chapter write stores the text DocIO reads from the same SFDT, so an SFDT it cannot parse is stored next to
    /// an empty <c>ContentText</c> and the split stops before it counts notes.
    /// </summary>
    [Fact]
    public async Task Split_ChapterSavedWithUnreadableSfdt_ReadsAsEmptyAndIsNotCounted()
    {
        await using var db = NewDb();
        var (bookId, chapterId, existingSceneId) = await SeedChapterAsync(db, footnotes: 1, endnotes: 0);
        await new ChapterService(db, BuildHubContext(), _sfdt)
            .SaveAsync(bookId, chapterId, UnreadableSfdt, null, null, null);
        Assert.Equal("", (await db.Chapters.SingleAsync(c => c.Id == chapterId)).ContentText);
        var logger = new CapturingLogger<SceneService>();
        var service = new SceneService(db, BuildHubContext(), logger);

        var scenes = await service.SplitScenesFromChapterAsync(bookId, chapterId, acceptNotesLoss: false);

        Assert.Equal(new[] { existingSceneId }, scenes.Select(s => s.Id));
        Assert.Empty(logger.At(LogLevel.Warning));
    }

    /// <summary>
    /// A stored SFDT cut off mid-string, which DocIO's <c>WordDocument.Save</c> throws on (the warning assertions
    /// prove it throws); its sentence stands in for manuscript text, which must never reach a log.
    /// </summary>
    private const string UnreadableSfdt = "{\"sec\":[{\"b\":[{\"i\":[{\"tlp\":\"" + ManuscriptSentence;

    private const string ManuscriptSentence = "A manuscript sentence that never reaches a log";

    [Fact]
    public async Task Controller_ChapterWithNotes_Answers409WithTheCodeAndCount_ThenSplitsWhenAccepted()
    {
        await using var db = NewDb();
        var (bookId, chapterId, _) = await SeedChapterAsync(db, footnotes: 2, endnotes: 0);
        var controller = new ScenesController(new SceneService(db, BuildHubContext()));

        var refused = await controller.SplitScenes(bookId, chapterId, acceptNotesLoss: false, CancellationToken.None);
        var conflict = Assert.IsType<ConflictObjectResult>(refused.Result);
        Assert.Equal(new SplitScenesBlockedDto("chapterHasNotes", 2), conflict.Value);

        var accepted = await controller.SplitScenes(bookId, chapterId, acceptNotesLoss: true, CancellationToken.None);
        var ok = Assert.IsType<OkObjectResult>(accepted.Result);
        Assert.Equal(2, Assert.IsAssignableFrom<IEnumerable<SceneSummaryDto>>(ok.Value).Count());
    }

    private async Task<(Guid BookId, Guid ChapterId, Guid ExistingSceneId)> SeedChapterAsync(
        AppDbContext db, int footnotes, int endnotes)
    {
        var sfdt = ChapterSfdt(footnotes, endnotes);
        var (text, wordCount) = _sfdt.GetTextFromSfdt(sfdt);
        var book = new Book { Id = Guid.NewGuid(), Title = "Notes Book" };
        var chapter = new Chapter
        {
            Id = Guid.NewGuid(),
            BookId = book.Id,
            Title = "Chapter",
            ContentSfdt = sfdt,
            ContentText = text,
            WordCount = wordCount
        };
        var existing = new Scene { Id = Guid.NewGuid(), ChapterId = chapter.Id, Title = "Existing", Order = 0, ContentSfdt = "{}" };
        db.Books.Add(book);
        db.Chapters.Add(chapter);
        db.Scenes.Add(existing);
        await db.SaveChangesAsync();
        return (book.Id, chapter.Id, existing.Id);
    }

    /// <summary>Two scenes split by a <c>***</c> line; the first scene's sentence carries the notes.</summary>
    private string ChapterSfdt(int footnotes, int endnotes)
    {
        using var source = new MemoryStream();
        using (var doc = WordprocessingDocument.Create(source, WordprocessingDocumentType.Document))
        {
            var main = doc.AddMainDocumentPart();
            var first = new W.Paragraph(new W.Run(new W.Text(
                "The first scene opens on a quiet street where nothing seems out of place at all.")));
            for (var id = 1; id <= footnotes; id++) first.Append(new W.Run(new W.FootnoteReference { Id = id }));
            for (var id = 1; id <= endnotes; id++) first.Append(new W.Run(new W.EndnoteReference { Id = id }));
            main.Document = new W.Document(new W.Body(
                first,
                Paragraph("***"),
                Paragraph("In the second scene the storm finally breaks and the whole town reacts to it.")));
            if (footnotes > 0)
                main.AddNewPart<FootnotesPart>().Footnotes = new W.Footnotes(
                    Enumerable.Range(1, footnotes).Select(id => new W.Footnote(Paragraph($"Footnote {id}")) { Id = id }));
            if (endnotes > 0)
                main.AddNewPart<EndnotesPart>().Endnotes = new W.Endnotes(
                    Enumerable.Range(1, endnotes).Select(id => new W.Endnote(Paragraph($"Endnote {id}")) { Id = id }));
        }
        source.Position = 0;
        var segment = Assert.Single(new DocxParserService().SplitIntoChapters(source));
        return _sfdt.ConvertToSfdt(segment.BodyElements, segment.Footnotes, segment.Endnotes).SfdtJson;
    }

    private static W.Paragraph Paragraph(string text)
        => new(new W.Run(new W.Text(text) { Space = SpaceProcessingModeValues.Preserve }));

    private static AppDbContext NewDb()
        => new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static IHubContext<BookSyncHub> BuildHubContext()
    {
        var clientProxy = new Mock<IClientProxy>();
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
