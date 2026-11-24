using System.IO;
using System.Text.Json;
using D365EntitySqlGenerator.Models;
using D365KnowledgeBase.Devbox;
using D365KnowledgeBase.Metadata;

namespace D365EntitySqlGenerator.Services;

/// <summary>
/// Scans a PackagesLocalDirectory and provides:
///  - fast name→file maps for entities and tables (used for loading &amp; nested-entity detection);
///  - a searchable list of entities with their datasource tables (built once, cached to disk).
/// The maps are a <see cref="MetadataElementIndex"/> (D365KnowledgeBase.Devbox); this class adds the search index.
/// </summary>
public sealed class MetadataIndex
{
    public string Root { get; }

    /// <summary>Name → file maps of AxDataEntityView and AxTable, built from paths only. Null until <see cref="BuildFileMaps"/>.</summary>
    public MetadataElementIndex? Elements { get; private set; }

    public List<EntityIndexEntry> Entities { get; private set; } = new();

    public MetadataIndex(string root) => Root = root;

    public int EntityCount => Elements?.Count(AxElementTypes.DataEntityView) ?? 0;
    public int TableCount => Elements?.Count(AxElementTypes.Table) ?? 0;

    /// <summary>Fast pass: build the entity/table file maps (path enumeration only).</summary>
    public void BuildFileMaps() =>
        Elements = MetadataElementIndex.Build(Root, AxElementTypes.DataEntityView, AxElementTypes.Table,
            AxElementTypes.Enum, AxElementTypes.EnumExtension, AxElementTypes.Edt, AxElementTypes.TableExtension,
            AxElementTypes.View, AxElementTypes.Query, AxElementTypes.Class);

    public string? EntityFile(string name) => Elements?.FindFile(AxElementTypes.DataEntityView, name);

    /// <summary>Every entity, name and file only — what the search falls back on before the index is built.</summary>
    public IEnumerable<EntityIndexEntry> EntitiesWithoutDataSources() =>
        (Elements?.Elements(AxElementTypes.DataEntityView) ?? Enumerable.Empty<MetadataElementRef>()).Select(e => new EntityIndexEntry
        {
            EntityName = e.Name,
            Package = e.Package,
            Model = e.Model,
            FilePath = e.FilePath,
        });

    // ---- Searchable datasource index (heavy; cached) -------------------------------------------

    private sealed class CacheDoc
    {
        public string Root { get; set; } = "";
        public List<EntityIndexEntry> Entities { get; set; } = new();
    }

    private static string CachePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "D365EntitySqlGenerator", "index-cache.json");

    public bool TryLoadCache()
    {
        try
        {
            if (!File.Exists(CachePath)) return false;
            var doc = JsonSerializer.Deserialize<CacheDoc>(File.ReadAllText(CachePath));
            if (doc == null || !string.Equals(doc.Root, Root, StringComparison.OrdinalIgnoreCase))
                return false;
            Entities = doc.Entities;
            return Entities.Count > 0;
        }
        catch { return false; }
    }

    private void SaveCache()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(CachePath)!);
            File.WriteAllText(CachePath,
                JsonSerializer.Serialize(new CacheDoc { Root = Root, Entities = Entities }));
        }
        catch { /* cache is best-effort */ }
    }

    /// <summary>
    /// Build the datasource search index by streaming each entity file. Reports progress as
    /// (done, total). Cancellable. Results are cached to disk on completion.
    /// </summary>
    public void BuildSearchIndex(IProgress<(int done, int total)>? progress, CancellationToken ct)
    {
        var entries = EntitiesWithoutDataSources().ToList();
        var total = entries.Count;

        for (int i = 0; i < entries.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var entry = entries[i];
            try
            {
                entry.DataSourceTables = EntityReader.ReadDataSourceTables(entry.FilePath);
                entry.RootTable = entry.DataSourceTables.FirstOrDefault() ?? "";   // first Table = root datasource
            }
            catch { /* skip unreadable files, keep name searchable */ }

            if (progress != null && (i % 200 == 0 || i == entries.Count - 1))
                progress.Report((i + 1, total));
        }

        Entities = entries;
        SaveCache();
    }
}
