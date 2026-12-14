using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Pagedraft.Api.Tests.LanguageEngine;

/// <summary>
/// Loads a gold set that is split across several files and judges each file on its own: a missing file, or
/// one with no usable entry after the metadata-row filter, is a defect in the run's inputs, so a total
/// carried by the other files can never hide it.
/// </summary>
internal static class GoldFileSet
{
    /// <summary>
    /// Returns every usable entry of every file, and a message naming the first file that is missing or
    /// yields none (null when all files are good).
    /// </summary>
    internal static (T[] Items, string? Problem) LoadEach<T>(
        string directory, IReadOnlyList<string> fileNames, JsonSerializerOptions options, Func<T, bool> isUsable)
    {
        var items = new List<T>();
        string? problem = null;
        foreach (var fileName in fileNames)
        {
            var path = Path.Combine(directory, fileName);
            if (!File.Exists(path))
            {
                problem ??= $"Gold file {fileName} is missing from {directory}.";
                continue;
            }
            var usable = (JsonSerializer.Deserialize<T[]>(File.ReadAllText(path), options) ?? Array.Empty<T>())
                .Where(isUsable)
                .ToArray();
            if (usable.Length == 0)
                problem ??= $"Gold file {fileName} holds no usable entries.";
            items.AddRange(usable);
        }
        return (items.ToArray(), problem);
    }
}
