using System.IO;
using System.Text.Json;
using D365KnowledgeBase.Devbox;
using D365KnowledgeBase.Metadata;

namespace D365EntitySqlGenerator.Services;

/// <summary>
/// Keeps the <see cref="TableInheritanceMap"/> (D365KnowledgeBase.Metadata) on disk between runs, because building it
/// reads every AxTable of the devbox (about 17,600 files, a few seconds).
/// </summary>
public static class TableInheritanceCache
{
    private sealed class CacheDoc
    {
        public string Root { get; set; } = "";
        public List<TableInheritanceEntry> Tables { get; set; } = new();
    }

    private static string CachePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "D365EntitySqlGenerator", "inheritance-cache.json");

    /// <summary>The map saved for this PackagesLocalDirectory, or null when there is none.</summary>
    public static TableInheritanceMap? TryLoad(string root)
    {
        try
        {
            if (!File.Exists(CachePath)) return null;
            var doc = JsonSerializer.Deserialize<CacheDoc>(File.ReadAllText(CachePath));
            if (doc == null || doc.Tables.Count == 0 ||
                !string.Equals(doc.Root, root, StringComparison.OrdinalIgnoreCase))
                return null;
            return new TableInheritanceMap(doc.Tables);
        }
        catch { return null; }
    }

    /// <summary>Reads every table of the index, then saves the map for the next run.</summary>
    public static TableInheritanceMap ScanAndSave(MetadataElementIndex elements)
    {
        var map = TableInheritanceMap.Build(elements);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(CachePath)!);
            File.WriteAllText(CachePath, JsonSerializer.Serialize(new CacheDoc
            {
                Root = elements.PackagesLocalDirectory,
                Tables = map.Entries.ToList(),
            }));
        }
        catch { /* cache is best-effort */ }
        return map;
    }
}
