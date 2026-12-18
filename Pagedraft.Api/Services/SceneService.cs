using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.SignalR;
using Pagedraft.Api.Data;
using Pagedraft.Api.Hubs;
using Pagedraft.Api.Hubs.Events;
using Pagedraft.Api.Models;
using Pagedraft.Api.Services.Analysis;

namespace Pagedraft.Api.Services;

public class SceneService
{
    private readonly AppDbContext _db;
    private readonly IHubContext<BookSyncHub> _hubContext;
    private readonly ILogger<SceneService>? _logger;

    public SceneService(AppDbContext db, IHubContext<BookSyncHub> hubContext, ILogger<SceneService>? logger = null)
    {
        _db = db;
        _hubContext = hubContext;
        _logger = logger;
    }

    public async Task<List<Scene>> GetAllByChapterAsync(Guid bookId, Guid chapterId, CancellationToken ct = default)
    {
        await EnsureChapterBelongsToBook(bookId, chapterId, ct);
        return await _db.Scenes
            .Where(s => s.ChapterId == chapterId)
            .OrderBy(s => s.Order)
            .ToListAsync(ct);
    }

    public async Task<Scene?> GetByIdAsync(Guid bookId, Guid chapterId, Guid sceneId, CancellationToken ct = default)
    {
        await EnsureChapterBelongsToBook(bookId, chapterId, ct);
        return await _db.Scenes
            .FirstOrDefaultAsync(s => s.ChapterId == chapterId && s.Id == sceneId, ct);
    }

    public async Task<Scene?> CreateAsync(Guid bookId, Guid chapterId, string title, int? order, string? contentSfdt, CancellationToken ct = default)
    {
        var chapter = await _db.Chapters
            .Include(c => c.Scenes)
            .FirstOrDefaultAsync(c => c.BookId == bookId && c.Id == chapterId, ct);
        if (chapter == null) return null;

        var existingOrders = chapter.Scenes.Select(s => s.Order).ToList();
        var nextOrder = order ?? (existingOrders.Count == 0 ? 0 : existingOrders.Max() + 1);
        if (existingOrders.Count > 0)
        {
            var used = new HashSet<int>(existingOrders);
            while (used.Contains(nextOrder)) nextOrder++;
        }

        var sfdt = !string.IsNullOrWhiteSpace(contentSfdt) ? contentSfdt : "{\"sections\":[{\"blocks\":[]}]}";
        var scene = new Scene
        {
            ChapterId = chapterId,
            Title = title,
            Order = nextOrder,
            ContentSfdt = sfdt
        };
        _db.Scenes.Add(scene);
        await _db.SaveChangesAsync(ct);

        // EVERY POST-COMMIT BROADCAST IN THIS FILE USES CancellationToken.None, NOT ct, and so does the
        // post-commit read in ReorderAsync. Same rule as BooksController.Update's post-commit re-query:
        // once SaveChangesAsync has landed the change, work that only ANNOUNCES or REPORTS it must not be
        // bound to the caller's token. On the request token, a client that goes away in this window takes
        // the announcement with it - the write is committed either way, but the other tabs open on this
        // book never receive the event and keep rendering the pre-change scene list until someone reloads.
        // ReorderAsync's trailing read is worse still: on a cancelled token it THROWS, so the caller is
        // told a reorder that in fact persisted had failed.
        await _hubContext.Clients.Group($"book:{bookId}")
            .SendAsync("SceneCreated", new SceneCreatedEvent(bookId, chapterId, scene.Id, scene.Title, scene.Order), CancellationToken.None);
        return scene;
    }

    public async Task<Scene?> UpdateAsync(Guid bookId, Guid chapterId, Guid sceneId, string? title, int? order, string? contentSfdt, CancellationToken ct = default)
    {
        var scene = await _db.Scenes
            .FirstOrDefaultAsync(s => s.ChapterId == chapterId && s.Id == sceneId, ct);
        if (scene == null) return null;

        if (title != null) scene.Title = title;
        if (order.HasValue) scene.Order = order.Value;
        if (contentSfdt != null) scene.ContentSfdt = contentSfdt;
        await _db.SaveChangesAsync(ct);

        await _hubContext.Clients.Group($"book:{bookId}")
            .SendAsync("SceneUpdated", new SceneUpdatedEvent(bookId, chapterId, sceneId, scene.UpdatedAt), CancellationToken.None);
        return scene;
    }

    public async Task<bool> DeleteAsync(Guid bookId, Guid chapterId, Guid sceneId, CancellationToken ct = default)
    {
        var scene = await _db.Scenes.FirstOrDefaultAsync(s => s.ChapterId == chapterId && s.Id == sceneId, ct);
        if (scene == null) return false;

        _db.Scenes.Remove(scene);
        await _db.SaveChangesAsync(ct);

        await _hubContext.Clients.Group($"book:{bookId}")
            .SendAsync("SceneDeleted", new SceneDeletedEvent(bookId, chapterId, sceneId), CancellationToken.None);
        return true;
    }

    public async Task<List<Scene>?> ReorderAsync(Guid bookId, Guid chapterId, List<(Guid SceneId, int Order)> newOrder, CancellationToken ct = default)
    {
        var chapter = await _db.Chapters.Include(c => c.Scenes).FirstOrDefaultAsync(c => c.BookId == bookId && c.Id == chapterId, ct);
        if (chapter == null) return null;

        var map = newOrder.ToDictionary(x => x.SceneId, x => x.Order);
        const int TempOffset = 10_000;

        foreach (var s in chapter.Scenes)
        {
            if (map.TryGetValue(s.Id, out var targetOrder))
                s.Order = TempOffset + targetOrder;
        }
        await _db.SaveChangesAsync(ct);

        foreach (var s in chapter.Scenes)
        {
            if (map.TryGetValue(s.Id, out var targetOrder))
                s.Order = targetOrder;
        }
        await _db.SaveChangesAsync(ct);

        var list = newOrder.Select(x => new SceneOrderItem(x.SceneId, x.Order)).ToList();
        await _hubContext.Clients.Group($"book:{bookId}")
            .SendAsync("ScenesReordered", new ScenesReorderedEvent(bookId, chapterId, list), CancellationToken.None);

        return await GetAllByChapterAsync(bookId, chapterId, CancellationToken.None);
    }

    /// <summary>
    /// <see cref="SplitScenesFromChapterAsync(Guid, Guid, bool, CancellationToken)"/> with the notes loss not accepted,
    /// so a chapter holding footnotes or endnotes throws <see cref="SceneSplitWouldDropNotesException"/>.
    /// </summary>
    public Task<List<Scene>> SplitScenesFromChapterAsync(Guid bookId, Guid chapterId, CancellationToken ct = default)
        => SplitScenesFromChapterAsync(bookId, chapterId, acceptNotesLoss: false, ct);

    /// <summary>
    /// Auto-split chapter content into scenes using SceneAutoSplitRules, replace existing scenes.
    /// Scenes are rebuilt from the chapter's plain text, which holds no footnotes or endnotes, so a chapter
    /// with notes loses them in its scenes. Unless <paramref name="acceptNotesLoss"/> is set, such a chapter
    /// is not split and <see cref="SceneSplitWouldDropNotesException"/> reports how many notes it holds, so
    /// the author can be asked first. Nothing is changed when it is thrown.
    /// </summary>
    public async Task<List<Scene>> SplitScenesFromChapterAsync(
        Guid bookId, Guid chapterId, bool acceptNotesLoss, CancellationToken ct = default)
    {
        var chapter = await _db.Chapters
            .Include(c => c.Scenes)
            .FirstOrDefaultAsync(c => c.BookId == bookId && c.Id == chapterId, ct);
        if (chapter == null)
            throw new InvalidOperationException("Chapter not found.");

        var text = chapter.ContentText ?? "";
        if (string.IsNullOrWhiteSpace(text))
            return await GetAllByChapterAsync(bookId, chapterId, ct);

        if (!acceptNotesLoss)
        {
            var noteCount = SfdtConversionService.CountNotes(chapter.ContentSfdt, _logger);
            if (noteCount > 0)
                throw new SceneSplitWouldDropNotesException(noteCount);
        }

        var scenes = SceneAutoSplitRules.Split(text, chapter.Title);

        _db.Scenes.RemoveRange(chapter.Scenes);
        await _db.SaveChangesAsync(ct);

        var created = new List<Scene>();
        for (var i = 0; i < scenes.Count; i++)
        {
            var (title, content) = scenes[i];
            var sfdt = SfdtConversionService.CreateMinimalSfdtFromText(content);
            var scene = new Scene
            {
                ChapterId = chapterId,
                Title = title,
                Order = i,
                ContentSfdt = sfdt
            };
            _db.Scenes.Add(scene);
            created.Add(scene);
        }
        await _db.SaveChangesAsync(ct);

        foreach (var scene in created)
        {
            await _hubContext.Clients.Group($"book:{bookId}")
                .SendAsync("SceneCreated", new SceneCreatedEvent(bookId, chapterId, scene.Id, scene.Title, scene.Order), CancellationToken.None);
        }

        return created;
    }

    public async Task<bool> ClearScenesForChapterAsync(Guid bookId, Guid chapterId, CancellationToken ct = default)
    {
        var chapter = await _db.Chapters
            .Include(c => c.Scenes)
            .FirstOrDefaultAsync(c => c.BookId == bookId && c.Id == chapterId, ct);
        if (chapter == null) return false;

        var clearedIds = chapter.Scenes.Select(s => s.Id).ToList();

        _db.Scenes.RemoveRange(chapter.Scenes);
        await _db.SaveChangesAsync(ct);

        await _hubContext.Clients.Group($"book:{bookId}")
            .SendAsync("ScenesCleared", new ScenesClearedEvent(bookId, chapterId, clearedIds), CancellationToken.None);

        return true;
    }

    private async Task EnsureChapterBelongsToBook(Guid bookId, Guid chapterId, CancellationToken ct)
    {
        var exists = await _db.Chapters.AnyAsync(c => c.BookId == bookId && c.Id == chapterId, ct);
        if (!exists)
            throw new InvalidOperationException("Chapter not found for this book.");
    }
}

/// <summary>
/// A scene split refused because the chapter holds footnotes or endnotes the scenes would not carry.
/// The caller asks the author and repeats the split with the loss accepted.
/// </summary>
public sealed class SceneSplitWouldDropNotesException : Exception
{
    public SceneSplitWouldDropNotesException(int noteCount)
        : base($"The chapter holds {noteCount} footnote(s) or endnote(s) that its scenes would not carry.")
        => NoteCount = noteCount;

    public int NoteCount { get; }
}
