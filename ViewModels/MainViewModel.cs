using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using D365EntitySqlGenerator.Models;
using D365EntitySqlGenerator.Services;
using D365KnowledgeBase.Labels;
using D365KnowledgeBase.Metadata;
using WpfKit.Settings;

namespace D365EntitySqlGenerator.ViewModels;

public sealed class MainViewModel : ObservableObject
{
    private const int MaxResults = 300;

    /// <summary>WPF renders at 12 by default; the font multiplier is applied to that.</summary>
    private const double BaseFontSize = 12;
    private const double MinFontScale = 0.5, MaxFontScale = 4.0;
    private const int MaxNestedLevels = 9;

    private readonly JsonSettingsStore<AppSettings> _settingsStore = AppSettings.Open();
    private readonly AppSettings _settings;

    /// <summary>The settings file, shared with the window that keeps its placement there.</summary>
    internal JsonSettingsStore<AppSettings> SettingsStore => _settingsStore;

    private MetadataIndex? _index;
    private EntityLoader? _meta;
    private SqlGenerator? _sql;
    private CancellationTokenSource? _indexCts;

    // en-US label texts. Null until the label-file map is loaded from cache or scanned; meanwhile an entity shows
    // its label reference alone.
    private LabelResolver? _labels;
    private CancellationTokenSource? _labelCts;
    private CancellationTokenSource? _inheritanceCts;

    private EntityInfo? _currentEntity;
    private readonly HashSet<string> _disabledExplicit = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<TreeNodeViewModel> _dsNodes = new();
    private readonly List<TreeNodeViewModel> _fieldNodes = new();
    private readonly List<TreeNodeViewModel> _allNodes = new();

    public MainViewModel()
    {
        _settings = _settingsStore.Settings;
        _fontScale = Math.Clamp(_settings.FontScale, MinFontScale, MaxFontScale);
        _fontScaleText = _fontScale.ToString(CultureInfo.InvariantCulture);
        _nestedLevels = Math.Clamp(_settings.NestedEntityLevels, 0, MaxNestedLevels);
        _nestedLevelsText = _nestedLevels.ToString(CultureInfo.InvariantCulture);
        BrowseFolderCommand = new RelayCommand(BrowseFolder);
        RefreshIndexCommand = new RelayCommand(() =>
        {
            StartIndexing(force: true);
            StartLabelScan();
            StartInheritanceScan();
        }, () => _index != null);
        CopySqlCommand = new RelayCommand(CopySql, () => HasSql);
        SaveSqlCommand = new RelayCommand(SaveSql, () => HasSql);
        ExpandAllCommand = new RelayCommand(() => SetAllExpanded(true), () => _allNodes.Count > 0);
        CollapseAllCommand = new RelayCommand(() => SetAllExpanded(false), () => _allNodes.Count > 0);

        if (!string.IsNullOrWhiteSpace(_settings.PackagesLocalDirectory)
            && Directory.Exists(_settings.PackagesLocalDirectory))
        {
            PackagesDirectory = _settings.PackagesLocalDirectory!;
            InitializeIndex();
        }
        else
        {
            StatusText = "Set your PackagesLocalDirectory to begin.";
        }
    }

    // ---- Bound properties ----------------------------------------------------------------------

    private string _packagesDirectory = "(not set)";
    public string PackagesDirectory { get => _packagesDirectory; set => Set(ref _packagesDirectory, value); }

    private double _fontScale;
    private string _fontScaleText;

    /// <summary>
    /// Font multiplier for the whole window, typed by the user. Applied to the window font size, which everything
    /// else inherits; saved to settings.json so the next launch opens at the same size.
    /// </summary>
    public string FontScaleText
    {
        get => _fontScaleText;
        set
        {
            if (!Set(ref _fontScaleText, value)) return;

            // Accept both decimal separators: the box is typed into, not parsed from a file.
            if (!double.TryParse((value ?? "").Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture,
                    out var scale))
                return;

            // Keep it usable: far enough either way to matter, not far enough to lose the window.
            scale = Math.Clamp(scale, MinFontScale, MaxFontScale);
            if (scale == _fontScale) return;

            _fontScale = scale;
            Raise(nameof(FontSize));
            _settings.FontScale = scale;
            _settingsStore.Save();
        }
    }

    public double FontSize => BaseFontSize * _fontScale;

    private int _nestedLevels;
    private string _nestedLevelsText;

    /// <summary>
    /// How many levels of nested entities are read to check fields of read-only nested datasources, typed by the user.
    /// Saved to settings.json; the open entity's SQL is regenerated.
    /// </summary>
    public string NestedLevelsText
    {
        get => _nestedLevelsText;
        set
        {
            if (!Set(ref _nestedLevelsText, value)) return;
            if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var levels)) return;

            levels = Math.Clamp(levels, 0, MaxNestedLevels);
            if (levels == _nestedLevels) return;

            _nestedLevels = levels;
            _settings.NestedEntityLevels = levels;
            _settingsStore.Save();
            RegenerateSql();
        }
    }

    private bool _syncingFacets;

    private string _searchText = "";
    public string SearchText
    {
        get => _searchText;
        set
        {
            if (Set(ref _searchText, value))
            {
                Raise(nameof(SearchActive));
                Raise(nameof(SearchEmpty));
                RefreshResults();
            }
        }
    }

    /// <summary>True once the user has typed something → the dropdowns become enabled.</summary>
    public bool SearchActive => SearchText.Trim().Length > 0;

    /// <summary>Drives the search-box placeholder visibility.</summary>
    public bool SearchEmpty => SearchText.Length == 0;

    // Three search facets (enabled when the search box has text).
    public ObservableCollection<EntityIndexEntry> ByNameResults { get; } = new();
    public ObservableCollection<EntityIndexEntry> ByRootResults { get; } = new();
    public ObservableCollection<EntityIndexEntry> ByDataSourceResults { get; } = new();

    private EntityIndexEntry? _selByName;
    public EntityIndexEntry? SelectedByName
    {
        get => _selByName;
        set { if (Set(ref _selByName, value) && value != null && !_syncingFacets) OnFacetSelected(value, 0); }
    }

    private EntityIndexEntry? _selByRoot;
    public EntityIndexEntry? SelectedByRoot
    {
        get => _selByRoot;
        set { if (Set(ref _selByRoot, value) && value != null && !_syncingFacets) OnFacetSelected(value, 1); }
    }

    private EntityIndexEntry? _selByDataSource;
    public EntityIndexEntry? SelectedByDataSource
    {
        get => _selByDataSource;
        set { if (Set(ref _selByDataSource, value) && value != null && !_syncingFacets) OnFacetSelected(value, 2); }
    }

    /// <summary>Selecting in one dropdown clears the other two, then loads the entity.</summary>
    private void OnFacetSelected(EntityIndexEntry value, int which)
    {
        _syncingFacets = true;
        if (which != 0) { _selByName = null; Raise(nameof(SelectedByName)); }
        if (which != 1) { _selByRoot = null; Raise(nameof(SelectedByRoot)); }
        if (which != 2) { _selByDataSource = null; Raise(nameof(SelectedByDataSource)); }
        _syncingFacets = false;
        LoadEntity(value);
    }

    public ObservableCollection<TreeNodeViewModel> Tree { get; } = new();

    private string _generatedSql = "";
    public string GeneratedSql
    {
        get => _generatedSql;
        set { if (Set(ref _generatedSql, value)) Raise(nameof(HasSql)); }
    }
    public bool HasSql => GeneratedSql.Length > 0;

    private string _statusText = "";
    public string StatusText { get => _statusText; set => Set(ref _statusText, value); }

    private string _selectedEntityName = "";
    public string SelectedEntityName { get => _selectedEntityName; set => Set(ref _selectedEntityName, value); }

    public ICommand BrowseFolderCommand { get; }
    public ICommand RefreshIndexCommand { get; }
    public ICommand CopySqlCommand { get; }
    public ICommand SaveSqlCommand { get; }
    public ICommand ExpandAllCommand { get; }
    public ICommand CollapseAllCommand { get; }

    // ---- Folder / indexing ---------------------------------------------------------------------

    private void BrowseFolder()
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "Select the D365 PackagesLocalDirectory" };
        if (_index != null && Directory.Exists(PackagesDirectory))
            dlg.InitialDirectory = PackagesDirectory;

        if (dlg.ShowDialog() == true)
        {
            PackagesDirectory = dlg.FolderName;
            _settings.PackagesLocalDirectory = dlg.FolderName;
            _settingsStore.Save();
            InitializeIndex();
        }
    }

    private void InitializeIndex()
    {
        StatusText = "Scanning packages…";
        ClearFacets();
        Tree.Clear();
        GeneratedSql = "";

        _labelCts?.Cancel();
        _inheritanceCts?.Cancel();
        _labels = null;

        var index = new MetadataIndex(PackagesDirectory);
        Task.Run(() =>
        {
            index.BuildFileMaps();
            var hadCache = index.TryLoadCache();
            var labels = EntityLabels.TryLoadCache(index.Root);
            // The FROM of a derived table depends on it, so it is ready before an entity can be opened.
            var inheritance = TableInheritanceCache.TryLoad(index.Root)
                              ?? TableInheritanceCache.ScanAndSave(index.Elements!);
            Application.Current.Dispatcher.Invoke(() =>
            {
                _index = index;
                _meta = new EntityLoader(index.Elements!);
                _sql = new SqlGenerator(_meta, inheritance);
                StatusText = $"{index.EntityCount:N0} entities, {index.TableCount:N0} tables found.";
                if (hadCache) StatusText += "  Search index loaded from cache.";
                else StartIndexing(force: false);

                _labels = labels;
                if (labels == null) StartLabelScan();
                RefreshResults();
            });
        });
    }

    /// <summary>
    /// Builds the en-US label-file map in the background (reads every label file descriptor: seconds), saves it,
    /// then gives the open entity its label text. On Re-index the previous map stays in use until the new one is ready.
    /// </summary>
    private void StartLabelScan()
    {
        if (_index == null) return;

        _labelCts?.Cancel();
        var cts = _labelCts = new CancellationTokenSource();
        var root = _index.Root;

        Task.Run(() =>
        {
            LabelResolver? labels = null;
            try { labels = EntityLabels.ScanAndCache(root); }
            catch { /* labels stay unresolved: the reference alone is shown */ }

            Application.Current.Dispatcher.Invoke(() =>
            {
                if (cts.IsCancellationRequested || _index == null ||
                    !string.Equals(_index.Root, root, StringComparison.OrdinalIgnoreCase))
                    return;   // superseded by another scan or another PackagesLocalDirectory
                if (labels != null) _labels = labels;
                RefreshEntityLabel();
            });
        });
    }

    /// <summary>Re-index: rebuilds the table inheritance map in the background; the previous one stays in use until then.</summary>
    private void StartInheritanceScan()
    {
        if (_index?.Elements == null || _meta == null) return;

        _inheritanceCts?.Cancel();
        var cts = _inheritanceCts = new CancellationTokenSource();
        var index = _index;
        var meta = _meta;

        Task.Run(() =>
        {
            TableInheritanceMap? map = null;
            try { map = TableInheritanceCache.ScanAndSave(index.Elements!); }
            catch { /* keep the current map */ }

            Application.Current.Dispatcher.Invoke(() =>
            {
                if (map == null || cts.IsCancellationRequested || !ReferenceEquals(_index, index))
                    return;   // superseded by another scan or another PackagesLocalDirectory
                _sql = new SqlGenerator(meta, map);
                RegenerateSql();
            });
        });
    }

    /// <summary>"Entity (label)" for the tree's entity node, or the name alone when it has no label.</summary>
    private string EntityTitle(EntityInfo entity)
    {
        var label = EntityLabels.Describe(entity, _labels);
        return label == null ? entity.Name : $"{entity.Name} ({label})";
    }

    /// <summary>Updates the open entity's label in the tree and the SQL header, keeping the tree's state.</summary>
    private void RefreshEntityLabel()
    {
        if (_currentEntity == null || Tree.Count == 0) return;
        Tree[0].Text = EntityTitle(_currentEntity);
        RegenerateSql();
    }

    private void StartIndexing(bool force)
    {
        if (_index == null) return;

        _indexCts?.Cancel();
        _indexCts = new CancellationTokenSource();
        var ct = _indexCts.Token;
        var index = _index;

        var progress = new Progress<(int done, int total)>(p =>
            StatusText = $"Indexing datasources… {p.done:N0} / {p.total:N0}");

        Task.Run(() =>
        {
            try
            {
                index.BuildSearchIndex(progress, ct);
                Application.Current.Dispatcher.Invoke(() =>
                {
                    StatusText = $"Search index ready ({index.Entities.Count:N0} entities).";
                    RefreshResults();
                });
            }
            catch (OperationCanceledException) { /* superseded */ }
        }, ct);
    }

    // ---- Search facets -------------------------------------------------------------------------

    private void ClearFacets()
    {
        ByNameResults.Clear();
        ByRootResults.Clear();
        ByDataSourceResults.Clear();
    }

    private void RefreshResults()
    {
        ClearFacets();
        if (_index == null) return;

        var q = SearchText.Trim();
        if (q.Length == 0) return;

        var source = _index.Entities.Count > 0
            ? _index.Entities
            : _index.EntitiesWithoutDataSources();
        var list = source.ToList();

        Fill(ByNameResults, list.Where(e =>
            e.EntityName.Contains(q, StringComparison.OrdinalIgnoreCase)));

        Fill(ByRootResults, list.Where(e =>
            e.RootTable.Contains(q, StringComparison.OrdinalIgnoreCase)));

        Fill(ByDataSourceResults, list.Where(e =>
            e.DataSourceTables.Skip(1).Any(t => t.Contains(q, StringComparison.OrdinalIgnoreCase))));
    }

    private static void Fill(ObservableCollection<EntityIndexEntry> target, IEnumerable<EntityIndexEntry> items)
    {
        foreach (var e in items.OrderBy(e => e.EntityName, StringComparer.OrdinalIgnoreCase).Take(MaxResults))
            target.Add(e);
    }

    // ---- Load + generate -----------------------------------------------------------------------

    private void LoadEntity(EntityIndexEntry entry)
    {
        if (_meta == null || _sql == null) return;
        try
        {
            var path = entry.FilePath.Length > 0 ? entry.FilePath : _index!.EntityFile(entry.EntityName);
            if (path == null) return;

            _currentEntity = _meta.LoadFile(path);
            _disabledExplicit.Clear();
            SelectedEntityName = _currentEntity.Name;
            BuildTree(_currentEntity);
            RegenerateSql();
            StatusText = $"Generated SQL for {_currentEntity.Name}.";
        }
        catch (Exception ex)
        {
            GeneratedSql = $"-- Failed to generate: {ex.Message}";
            Tree.Clear();
        }
    }

    /// <summary>The text of a label reference, once the labels are loaded.</summary>
    private string? LabelText(string reference) =>
        _labels != null && _labels.TryResolve(reference, out var text) ? text : null;

    private void RegenerateSql()
    {
        if (_currentEntity == null || _sql == null) return;
        GeneratedSql = _sql.Generate(_currentEntity, BuildEffectiveDisabledSet(),
            EntityLabels.Describe(_currentEntity, _labels), _nestedLevels, LabelText);
    }

    // ---- Tree ----------------------------------------------------------------------------------

    private void BuildTree(EntityInfo entity)
    {
        Tree.Clear();
        _dsNodes.Clear();
        _fieldNodes.Clear();
        _allNodes.Clear();

        var root = new TreeNodeViewModel
        {
            Text = EntityTitle(entity),
            Foreground = entity.IsReadOnly ? TreeNodeViewModel.Red : TreeNodeViewModel.Accent,
            ToolTip = $"{entity.Package} / {entity.Model}",
        };
        Tree.Add(root);

        if (!entity.DataManagementEnabled)
            root.Add(new TreeNodeViewModel
            {
                Text = "⚠ NOT data-management enabled (no staging table)",
                Foreground = TreeNodeViewModel.Red,
            });
        if (entity.IsReadOnly)
            root.Add(new TreeNodeViewModel
            {
                Text = "⚠ Read-only entity — every field is RDD_ (not importable)",
                Foreground = TreeNodeViewModel.Red,
            });

        // Data Sources first (per request), then Fields.
        var dsFolder = root.Add(new TreeNodeViewModel { Text = "Data Sources" });
        if (entity.RootDataSource != null)
            dsFolder.Add(BuildDsNode(entity.RootDataSource, isRoot: true));

        var fieldsFolder = root.Add(new TreeNodeViewModel { Text = $"Fields ({entity.Fields.Count})", IsExpanded = false });
        foreach (var f in entity.Fields)
        {
            var node = f.IsComputed
                ? new TreeNodeViewModel
                {
                    Text = $"{f.Name}  (computed {f.UnmappedType})",
                    Foreground = TreeNodeViewModel.Muted,
                    IsExpanded = false,
                }
                : new TreeNodeViewModel
                {
                    Text = $"{f.Name}  ⇐  {f.DataSource}.{f.DataField}",
                    IsExpanded = false,
                    ToolTip = $"{f.DataSource}.{f.DataField} → {f.Name}",
                    FieldDataSource = f.DataSource,
                };
            fieldsFolder.Add(node);
            _fieldNodes.Add(node);
        }

        CollectAllNodes(Tree);
    }

    private TreeNodeViewModel BuildDsNode(EntityDataSourceInfo ds, bool isRoot)
    {
        var flags = new List<string>();
        if (isRoot) flags.Add("root");
        if (ds.IsNestedEntity) flags.Add("nested entity");
        if (ds.IsReadOnly) flags.Add("read-only");
        var suffix = flags.Count > 0 ? $"  [{string.Join(", ", flags)}]" : "";

        Brush color = ds.IsReadOnly ? TreeNodeViewModel.Red
            : ds.IsNestedEntity ? TreeNodeViewModel.Muted
            : TreeNodeViewModel.Normal;

        var node = new TreeNodeViewModel
        {
            Text = $"{ds.Name} : {ds.Table}{suffix}",
            Foreground = color,
            ToolTip = $"Join: {ds.JoinMode}",
            DataSource = ds,
            ShowCheckbox = !isRoot,        // the root is the FROM clause; it cannot be disabled
        };
        node.OnToggled = OnDataSourceToggled;
        _dsNodes.Add(node);

        // Non-checkable "Filters" subnode listing the datasource's ranges / date-effectivity.
        var filters = BuildFilterLines(ds);
        if (filters.Count > 0)
        {
            var filtersNode = node.Add(new TreeNodeViewModel
            {
                Text = "Filters",
                Foreground = TreeNodeViewModel.Muted,
                IsExpanded = false,
            });
            foreach (var f in filters)
                filtersNode.Add(new TreeNodeViewModel
                {
                    Text = f,
                    Foreground = TreeNodeViewModel.Muted,
                    IsExpanded = false,
                });
        }

        foreach (var child in ds.Children)
            node.Add(BuildDsNode(child, isRoot: false));
        return node;
    }

    /// <summary>Human-readable filter descriptions for a datasource: its query ranges (excluding the
    /// implicit DataAreaId company range) plus a date-effectivity line when ApplyDateFilter is set.</summary>
    private static List<string> BuildFilterLines(EntityDataSourceInfo ds)
    {
        var lines = new List<string>();
        foreach (var rg in ds.Ranges)
        {
            if (string.Equals(rg.Field, "DataAreaId", StringComparison.OrdinalIgnoreCase))
                continue;
            lines.Add($"{rg.Field} = {rg.Value}");
        }
        if (ds.ApplyDateFilter)
            lines.Add("@DateExecution BETWEEN ValidFrom AND ValidTo");
        return lines;
    }

    private void OnDataSourceToggled(TreeNodeViewModel node)
    {
        if (node.DataSource == null) return;

        if (node.IsChecked)
        {
            // Re-enable this datasource and its whole subtree.
            foreach (var name in node.DataSource.SelfAndDescendants().Select(d => d.Name))
                _disabledExplicit.Remove(name);
        }
        else
        {
            _disabledExplicit.Add(node.DataSource.Name);
        }

        RecomputeStates();
        RegenerateSql();
    }

    /// <summary>Reflect the effective enabled/disabled state onto every node, then dim accordingly.</summary>
    private void RecomputeStates()
    {
        foreach (var n in _dsNodes)
        {
            if (n.DataSource == null) continue;
            var disabled = IsEffectivelyDisabled(n.DataSource);
            n.SetCheckedSilently(!disabled);
            n.IsDimmed = disabled;
        }
        foreach (var n in _fieldNodes)
        {
            var ds = n.FieldDataSource != null ? _currentEntity?.FindDataSource(n.FieldDataSource) : null;
            n.IsDimmed = ds != null && IsEffectivelyDisabled(ds);
        }
    }

    private bool IsEffectivelyDisabled(EntityDataSourceInfo ds)
    {
        for (var d = ds; d != null; d = d.Parent)
            if (_disabledExplicit.Contains(d.Name)) return true;
        return false;
    }

    private HashSet<string> BuildEffectiveDisabledSet()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var n in _dsNodes)
            if (n.DataSource != null && IsEffectivelyDisabled(n.DataSource))
                set.Add(n.DataSource.Name);
        return set;
    }

    private void CollectAllNodes(IEnumerable<TreeNodeViewModel> nodes)
    {
        foreach (var n in nodes)
        {
            _allNodes.Add(n);
            CollectAllNodes(n.Children);
        }
    }

    private void SetAllExpanded(bool expanded)
    {
        foreach (var n in _allNodes)
            n.IsExpanded = expanded || ReferenceEquals(n, Tree.FirstOrDefault()); // keep root open on collapse
    }

    // ---- Clipboard / file ----------------------------------------------------------------------

    private void CopySql()
    {
        if (HasSql) Clipboard.SetText(GeneratedSql);
    }

    private void SaveSql()
    {
        if (!HasSql) return;
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Save SQL script",
            FileName = (SelectedEntityName.Length > 0 ? SelectedEntityName : "entity") + ".sql",
            DefaultExt = ".sql",
            Filter = "SQL script (*.sql)|*.sql|All files (*.*)|*.*",
        };
        if (dlg.ShowDialog() == true)
        {
            File.WriteAllText(dlg.FileName, GeneratedSql);
            StatusText = $"Saved {Path.GetFileName(dlg.FileName)}.";
        }
    }
}
