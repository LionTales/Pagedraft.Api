using System;
using System.IO;
using System.Text.Json;
using GoldFileSet = Pagedraft.Api.Tests.LanguageEngine.GoldFileSet;
using Xunit;

namespace Pagedraft.Api.Tests;

public sealed class GoldFileSetTests : IDisposable
{
    private const string Good = """[{"_README":"note"},{"id":"a","chapters":[1]}]""";
    private const string MetadataOnly = """[{"_README":"note"}]""";

    private sealed class Book
    {
        public string Id { get; set; } = "";
        public int[] Chapters { get; set; } = Array.Empty<int>();
    }

    private readonly string _dir = Directory.CreateTempSubdirectory("goldfileset").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private (Book[] Items, string? Problem) Load() => GoldFileSet.LoadEach<Book>(
        _dir, new[] { "first.json", "second.json" }, new JsonSerializerOptions { PropertyNameCaseInsensitive = true },
        b => b.Chapters.Length > 0);

    [Fact]
    public void BothFilesGood_NoProblem()
    {
        File.WriteAllText(Path.Combine(_dir, "first.json"), Good);
        File.WriteAllText(Path.Combine(_dir, "second.json"), Good);

        var (items, problem) = Load();

        Assert.Null(problem);
        Assert.Equal(2, items.Length);
    }

    [Fact]
    public void SecondFileMissing_FirstFileCarriesTheTotal_StillAProblem()
    {
        File.WriteAllText(Path.Combine(_dir, "first.json"), Good);

        var (items, problem) = Load();

        Assert.NotEmpty(items);
        Assert.Contains("second.json", problem);
    }

    [Fact]
    public void SecondFileMetadataOnly_FirstFileCarriesTheTotal_StillAProblem()
    {
        File.WriteAllText(Path.Combine(_dir, "first.json"), Good);
        File.WriteAllText(Path.Combine(_dir, "second.json"), MetadataOnly);

        var (items, problem) = Load();

        Assert.NotEmpty(items);
        Assert.Contains("second.json", problem);
    }
}
