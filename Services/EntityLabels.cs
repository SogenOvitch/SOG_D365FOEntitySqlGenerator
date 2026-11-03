using System.IO;
using System.Text.Json;
using D365KnowledgeBase.Labels;
using D365KnowledgeBase.Metadata;

namespace D365EntitySqlGenerator.Services;

/// <summary>
/// The entity's label as shown in the tree and the SQL header: "@File:Id = en-US text".
/// Resolving a reference is <see cref="LabelResolver"/> (D365KnowledgeBase.Labels); this class keeps the
/// resolver's label-file map on disk between runs, because building it reads every label file descriptor of the
/// devbox (about 57,000 files, a few seconds), and decides how each case is displayed.
/// </summary>
public static class EntityLabels
{
    private sealed class CacheDoc
    {
        public string Root { get; set; } = "";
        public string Language { get; set; } = "";
        public Dictionary<string, string> LabelFiles { get; set; } = new();
    }

    private static string CachePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "D365EntitySqlGenerator", "label-cache.json");

    /// <summary>The resolver saved for this PackagesLocalDirectory, or null when there is none.</summary>
    public static LabelResolver? TryLoadCache(string root)
    {
        try
        {
            if (!File.Exists(CachePath)) return null;
            var doc = JsonSerializer.Deserialize<CacheDoc>(File.ReadAllText(CachePath));
            if (doc == null || doc.LabelFiles.Count == 0 ||
                !string.Equals(doc.Root, root, StringComparison.OrdinalIgnoreCase))
                return null;
            return new LabelResolver(doc.Language, doc.LabelFiles);
        }
        catch { return null; }
    }

    /// <summary>Scans every en-US label file of the devbox, then saves the map for the next run.</summary>
    public static LabelResolver ScanAndCache(string root)
    {
        var resolver = LabelResolver.Scan(root, LabelLanguages.Base);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(CachePath)!);
            File.WriteAllText(CachePath, JsonSerializer.Serialize(new CacheDoc
            {
                Root = root,
                Language = resolver.Language,
                LabelFiles = resolver.ContentFiles.ToDictionary(kv => kv.Key, kv => kv.Value),
            }));
        }
        catch { /* cache is best-effort */ }
        return resolver;
    }

    /// <summary>
    /// How the entity's label is shown, or null when it has none: "@File:Id = text", "@File:Id = &lt;label not
    /// found&gt;" when the reference resolves to nothing, plain text as is, and the reference alone while the label
    /// index is still being built (<paramref name="labels"/> null). Label texts are stored on one line, so the result
    /// is always a single line (safe in a SQL comment).
    /// </summary>
    public static string? Describe(EntityInfo entity, LabelResolver? labels)
    {
        var label = (entity.Label ?? "").Trim();
        if (label.Length == 0) return null;
        if (!LabelReference.IsReference(label) || labels == null) return label;
        return labels.TryResolve(label, out var text) ? $"{label} = {text}" : $"{label} = <label not found>";
    }
}
