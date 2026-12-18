using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Wordprocessing;

namespace Pagedraft.Api.Services;

public record RawChapterSegment
{
    public required string Title { get; init; }
    public string? PartName { get; init; }
    public int Order { get; init; }
    public required List<OpenXmlElement> BodyElements { get; init; }

    /// <summary>
    /// The source document's whole footnotes part, shared by every segment of one import. A body
    /// <c>w:footnoteReference</c> resolves its id against this part, so the chapter's minimal package
    /// must carry it or Syncfusion NREs on the reference. Null when the source has no footnotes.
    /// </summary>
    public Footnotes? Footnotes { get; init; }

    /// <summary>The source document's endnotes part, carried for the same reason as <see cref="Footnotes"/>.</summary>
    public Endnotes? Endnotes { get; init; }
}
