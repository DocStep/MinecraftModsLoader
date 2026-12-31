using System.IO;
using System.Net.Http;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ModsLoader.Core;

namespace ModsLoader.App;

public partial class MainWindow : Window
{
    private sealed class TabPreviewState
    {
        public List<PreviewItem> Items { get; } = new();
        public bool Loaded { get; set; }
        public string Signature { get; set; } = "";
        public string EmptyText { get; set; } = "Load a list to choose mods before downloading";
        public int SortAvailability { get; set; }
        public HashSet<string> SelectedKeys { get; } = new();
        public string? SelectionAnchor { get; set; }
        public HashSet<string> ExcludedProjectIds { get; } = new();
    }

    private static readonly IBrush SelectedRowBrush = new SolidColorBrush(Color.Parse("#356AA5"));
    private static readonly IBrush SourceRowBrush = new SolidColorBrush(Color.Parse("#20344B"));
    private static readonly IBrush AddedRowBrush = new SolidColorBrush(Color.Parse("#3B2B55"));
    private static readonly IBrush SeparatorBrush = new SolidColorBrush(Color.Parse("#3A3A42"));

    private readonly string[] _tabs = { "Collection", "Modpack", "Google Sheet", "Excel", "List", "Rebuild" };
    private string _activeTab = "Collection";
    private CancellationTokenSource? _cts;
    private bool _busy;
    private readonly Dictionary<string, TabPreviewState> _tabStates = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<PreviewItem>> _addedItemsBySignature = new();
    private Dictionary<string, bool> _wantSelections = new();
    private Dictionary<string, bool> _getSelections = new();
    private Dictionary<string, bool> _rebuildSelections = new();
    private readonly Dictionary<string, CheckBox> _previewBoxes = new();
    private readonly Dictionary<string, CheckBox> _wantBoxes = new();
    private readonly Dictionary<string, Border> _previewRowBorders = new();
    private readonly Dictionary<string, IBrush> _previewRowBaseBrushes = new();
    private readonly Dictionary<string, TextBlock> _rebuiltTexts = new();
    private static readonly HttpClient IconHttp = new();
    private static readonly Dictionary<string, Bitmap> IconCache = new();
    private int _previewGeneration;
    private string _autoRebuildMode = AutoRebuildModes.Minor;
    private bool _wrongFolderWarning = true;
    private readonly Dictionary<string, TargetPackEntry> _targetCatalog = new();
    private readonly List<string> _logLines = new();
    private CancellationTokenSource? _rootDebounceCts;
    private CancellationTokenSource? _auditDebounceCts;
    private readonly object _debounceLock = new();
    private readonly List<FileSystemWatcher> _watchers = new();
    private string _lastAuditWarnings = "";
    private bool _closing;

    private TabPreviewState GetTabState(string tab)
    {
        if (!_tabStates.TryGetValue(tab, out var state))
        {
            state = new TabPreviewState();
            _tabStates[tab] = state;
        }
        return state;
    }

    private TabPreviewState ActiveState => GetTabState(_activeTab);

    private static TextBlock? StatusBlockFor(MainWindow w, string tab) => tab switch
    {
        "Collection" => w.CollectionStatusText,
        "List" => w.ListStatusText,
        "Modpack" => w.ModpackStatusText,
        "Excel" => w.ExcelStatusText,
        "Google Sheet" => w.SheetStatusText,
        _ => null
    };

    private static Button? LoadButtonFor(MainWindow w, string tab) => tab switch
    {
        "Collection" => w.CollectionLoadButton,
        "List" => w.ListLoadButton,
        "Modpack" => w.ModpackLoadButton,
        "Excel" => w.ExcelLoadButton,
        "Google Sheet" => w.SheetLoadButton,
        _ => null
    };

    public MainWindow()
    {
        InitializeComponent();
        DarkTitleBar.Attach(this);
        LoaderCombo.ItemsSource = Loaders.All.Select(Loaders.Display).ToList();
        LoaderCombo.SelectedItem = Loaders.Display(Loaders.Fabric);
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DropEvent, OnDrop);
        AddHandler(KeyDownEvent, Window_KeyDown);
        LoadSettings();
        ShowTab(_activeTab);
        var initialRoot = RootBox.Text?.Trim() ?? "";
        ConfigureWatcher(initialRoot);
        AuditAndRefreshTracker(initialRoot, true, false);
        RootBox.TextChanged += (_, _) => ScheduleRootDebounce();
        RootBox.LostFocus += (_, _) =>
        {
            UpdateRootWarning(RootBox.Text?.Trim() ?? "");
            AuditAndRefreshTracker(RootBox.Text?.Trim() ?? "", true, false);
        };
        foreach (var cb in new[] { ChkMods, ChkCleanMods, ChkResourcepacks, ChkCleanResourcepacks, ChkShaders, ChkCleanShaders })
            cb.IsCheckedChanged += (_, _) => UpdateRootWarning(RootBox.Text?.Trim() ?? "");
        UpdateRootWarning(initialRoot);
        Opened += async (_, _) => await FillLatestVersionIfEmptyAsync();
        Closing += (_, _) =>
        {
            _closing = true;
            lock (_debounceLock)
            {
                _rootDebounceCts?.Cancel();
                _rootDebounceCts?.Dispose();
                _rootDebounceCts = null;
                _auditDebounceCts?.Cancel();
                _auditDebounceCts?.Dispose();
                _auditDebounceCts = null;
            }
            DisposeWatchers();
            SaveSettings();
        };
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = e.DataTransfer.Contains(DataFormat.File) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void OnDrop(object? sender, DragEventArgs e)
    {
        var path = e.DataTransfer.TryGetFile()?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(path)) return;
        e.Handled = true;

        if (Directory.Exists(path))
        {
            RootBox.Text = path;
            return;
        }
        var ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
        if (ext == ".xlsx")
        {
            ExcelBox.Text = path;
            SelectTab("Excel");
        }
        else if (ext == ".txt")
        {
            ListTextBox.Text = await File.ReadAllTextAsync(path);
            SelectTab("List");
        }
        else if (ext == ".url")
        {
            var url = ReadUrlFile(path);
            if (url == null) return;
            switch (_activeTab)
            {
                case "Modpack": ModpackBox.Text = url; break;
                case "Google Sheet": SheetBox.Text = url; break;
                default: CollectionBox.Text = url; SelectTab("Collection"); break;
            }
        }
        else if (ext == ".jar")
        {
            JarPathBox.Text = path;
            SelectTab("Rebuild");
        }
    }

    private static string? ReadUrlFile(string path)
    {
        try
        {
            var match = System.Text.RegularExpressions.Regex.Match(File.ReadAllText(path), @"https?://\S+");
            return match.Success ? match.Value.Trim() : null;
        }
        catch { return null; }
    }

    private static string? ReadUrlOrPath(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return input;
        var s = input.Trim().Trim('"');
        if (File.Exists(s) && System.IO.Path.GetExtension(s).Equals(".url", StringComparison.OrdinalIgnoreCase))
            return ReadUrlFile(s) ?? input;
        return input;
    }

    private async void BrowseRoot_Click(object? sender, RoutedEventArgs e)
    {
        var options = new FolderPickerOpenOptions { Title = "Select Minecraft client root", AllowMultiple = false };
        var folders = await StorageProvider.OpenFolderPickerAsync(options);
        var path = folders.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(path)) RootBox.Text = path;
    }

    private async void BrowseExcel_Click(object? sender, RoutedEventArgs e)
    {
        var options = new FilePickerOpenOptions
        {
            Title = "Select Excel file",
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("Excel workbook") { Patterns = new[] { "*.xlsx" } },
                FilePickerFileTypes.All
            }
        };
        var files = await StorageProvider.OpenFilePickerAsync(options);
        var path = files.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(path)) ExcelBox.Text = path;
    }

    private void TabList_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (TabList == null || CollectionPanel == null) return;
        var idx = TabList.SelectedIndex;
        if (idx >= 0 && idx < _tabs.Length) ShowTab(_tabs[idx]);
    }

    private void SelectTab(string tab)
    {
        var idx = Array.IndexOf(_tabs, tab);
        if (idx < 0) return;
        if (TabList.SelectedIndex == idx) ShowTab(tab);
        else TabList.SelectedIndex = idx;
    }

    private void ShowTab(string tab)
    {
        _activeTab = tab;
        if (CollectionPanel == null) return;
        CollectionPanel.IsVisible = tab == "Collection";
        ListPanel.IsVisible = tab == "List";
        ModpackPanel.IsVisible = tab == "Modpack";
        ExcelPanel.IsVisible = tab == "Excel";
        SheetPanel.IsVisible = tab == "Google Sheet";
        RebuildPanel.IsVisible = tab == "Rebuild";
        var isRebuild = tab == "Rebuild";
        PreviewCard.IsVisible = !isRebuild;
        TrackedCard.IsVisible = isRebuild;
        OptionsCard.IsVisible = !isRebuild;
        if (MainOuterGrid.ColumnDefinitions.Count > 1)
            MainOuterGrid.ColumnDefinitions[1].Width = isRebuild ? new GridLength(0) : new GridLength(224);
        Grid.SetColumnSpan(MainLeftGrid, isRebuild ? 2 : 1);
        if (isRebuild && string.IsNullOrWhiteSpace(PatchedMcBox.Text)) PatchedMcBox.Text = McVersionBox.Text;
        AuditAndRefreshTracker(RootBox.Text?.Trim() ?? "", true, false);
        if (isRebuild)
        {
            return;
        }
        var state = ActiveState;
        RenderPreview(state);
        UpdatePreviewStatus();
    }

    private void SetTabStatus(string tab, string text)
    {
        var block = StatusBlockFor(this, tab);
        if (block != null) block.Text = text;
    }

    private void SetLoadButtonsEnabled(bool enabled)
    {
        foreach (var tab in _tabs)
        {
            var button = LoadButtonFor(this, tab);
            if (button != null) button.IsEnabled = enabled;
        }
    }

    private void LoadSettings()
    {
        var s = AppSettings.Load();
        CollectionBox.Text = s.Collection;
        ListTextBox.Text = s.ListText;
        ModpackBox.Text = s.Modpack;
        ExcelBox.Text = s.ExcelPath;
        SheetBox.Text = s.SheetUrl;
        RootBox.Text = string.IsNullOrWhiteSpace(s.ClientRoot) ? Environment.CurrentDirectory : s.ClientRoot;
        McVersionBox.Text = s.McVersion;
        var savedLoader = Loaders.Normalize(s.Loader);
        LoaderCombo.SelectedItem = Loaders.Display(Loaders.All.Contains(savedLoader) ? savedLoader : Loaders.Fabric);
        if (LoaderCombo.SelectedItem == null) LoaderCombo.SelectedIndex = 0;
        ChkMods.IsChecked = s.DownloadMods;
        ChkResourcepacks.IsChecked = s.DownloadResourcepacks;
        ChkShaders.IsChecked = s.DownloadShaders;
        ChkCleanMods.IsChecked = s.CleanMods;
        ChkCleanResourcepacks.IsChecked = s.CleanResourcepacks;
        ChkCleanShaders.IsChecked = s.CleanShaders;
        ChkDeps.IsChecked = s.WithDeps;
        ChkReleases.IsChecked = s.ReleasesOnly;
        ChkAutoRebuild.IsChecked = s.AutoRebuild;
        _autoRebuildMode = AutoRebuildModes.Normalize(s.AutoRebuildMode);
        _wrongFolderWarning = s.WrongFolderWarning;
        _targetCatalog.Clear();
        foreach (var entry in s.TargetCatalog ?? new List<TargetPackEntry>())
        {
            if (!string.IsNullOrWhiteSpace(entry.Key))
                _targetCatalog[entry.Key] = entry;
        }
        var savedWant = s.WantSelections is { Count: > 0 } ? s.WantSelections : s.ModSelections;
        _wantSelections = new Dictionary<string, bool>(savedWant ?? new());
        _getSelections = new Dictionary<string, bool>(s.GetSelections ?? new());
        _rebuildSelections = new Dictionary<string, bool>(s.RebuildSelections ?? new());
        JarPathBox.Text = s.JarPath ?? "";
        PatchedMcBox.Text = s.PatchVersion ?? "";
        if (_tabs.Contains(s.ActiveTab)) _activeTab = s.ActiveTab;
        TabList.SelectedIndex = Array.IndexOf(_tabs, _activeTab);
    }

    private void SaveSettings()
    {
        var s = new AppSettings
        {
            Collection = CollectionBox.Text?.Trim() ?? "",
            ListText = ListTextBox.Text ?? "",
            Modpack = ModpackBox.Text?.Trim() ?? "",
            ExcelPath = ExcelBox.Text?.Trim() ?? "",
            SheetUrl = SheetBox.Text?.Trim() ?? "",
            ClientRoot = RootBox.Text?.Trim() ?? "",
            McVersion = McVersionBox.Text?.Trim() ?? "",
            Loader = Loaders.Normalize(LoaderCombo.SelectedItem?.ToString() ?? Loaders.Fabric),
            DownloadMods = ChkMods.IsChecked == true,
            DownloadResourcepacks = ChkResourcepacks.IsChecked == true,
            DownloadShaders = ChkShaders.IsChecked == true,
            CleanMods = ChkCleanMods.IsChecked == true,
            CleanResourcepacks = ChkCleanResourcepacks.IsChecked == true,
            CleanShaders = ChkCleanShaders.IsChecked == true,
            WithDeps = ChkDeps.IsChecked == true,
            ReleasesOnly = ChkReleases.IsChecked == true,
            AutoRebuild = ChkAutoRebuild.IsChecked == true,
            AutoRebuildDownloads = ChkAutoRebuild.IsChecked == true,
            AutoRebuildMode = _autoRebuildMode,
            WrongFolderWarning = _wrongFolderWarning,
            TargetCatalog = _targetCatalog.Values.OrderBy(e => e.Title).ThenBy(e => e.Key).ToList(),
            ActiveTab = _activeTab,
            WantSelections = new Dictionary<string, bool>(_wantSelections),
            GetSelections = new Dictionary<string, bool>(_getSelections),
            RebuildSelections = new Dictionary<string, bool>(_rebuildSelections),
            JarPath = JarPathBox.Text?.Trim() ?? "",
            PatchVersion = PatchedMcBox.Text?.Trim() ?? ""
        };
        s.Save();
    }

    private async void LatestButton_Click(object? sender, RoutedEventArgs e)
    {
        await FillLatestVersionAsync();
    }

    private async Task FillLatestVersionIfEmptyAsync()
    {
        if (!string.IsNullOrWhiteSpace(McVersionBox.Text)) return;
        await FillLatestVersionAsync();
    }

    private async Task FillLatestVersionAsync()
    {
        try
        {
            using var client = new ModrinthClient();
            var latest = await client.GetLatestMinecraftVersionAsync();
            if (!string.IsNullOrWhiteSpace(latest)) McVersionBox.Text = latest;
        }
        catch (Exception ex)
        {
            AppendLog($"Could not fetch latest Minecraft version: {ex.Message}");
        }
    }

    private void AppendLog(string line)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => AppendLog(line));
            return;
        }
        _logLines.Add($"[{DateTime.Now:HH:mm:ss}] {line}");
        if (_logLines.Count > 5000) _logLines.RemoveRange(0, _logLines.Count - 5000);
        LogText.Text = string.Join(Environment.NewLine, _logLines);
        Dispatcher.UIThread.Post(() =>
        {
            if (!_closing) LogScroll.ScrollToEnd();
        }, DispatcherPriority.Background);
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        DownloadButton.IsEnabled = !busy;
        CancelButton.IsEnabled = busy;
        Progress.IsVisible = busy;
        RootBox.IsEnabled = McVersionBox.IsEnabled = LoaderCombo.IsEnabled = !busy;
        CollectionBox.IsEnabled = ListTextBox.IsEnabled = ModpackBox.IsEnabled = ExcelBox.IsEnabled = SheetBox.IsEnabled = !busy;
        ChkMods.IsEnabled = ChkResourcepacks.IsEnabled = ChkShaders.IsEnabled = !busy;
        ChkCleanMods.IsEnabled = ChkCleanResourcepacks.IsEnabled = ChkCleanShaders.IsEnabled = !busy;
        ChkDeps.IsEnabled = ChkReleases.IsEnabled = ChkAutoRebuild.IsEnabled = !busy;
        TabList.IsEnabled = !busy;
        BrowseRootButton.IsEnabled = BrowseExcelButton.IsEnabled = !busy;
        SetLoadButtonsEnabled(!busy);
        SelectAllButton.IsEnabled = SelectNoneButton.IsEnabled = !busy;
        AddModBox.IsEnabled = AddModButton.IsEnabled = !busy;
        ImportTargetButton.IsEnabled = ExportTargetButton.IsEnabled = !busy;
        SettingsButton.IsEnabled = !busy;
        BrowseJarButton.IsEnabled = PatchJarButton.IsEnabled = RefreshTrackedButton.IsEnabled = !busy;
        JarPathBox.IsEnabled = PatchedMcBox.IsEnabled = !busy;
        StatusText.Text = busy ? "Working..." : "";
    }

    private void SelectAll_Click(object? sender, RoutedEventArgs e)
    {
        SetAllPreviewChecks(true);
    }

    private void SelectNone_Click(object? sender, RoutedEventArgs e)
    {
        SetAllPreviewChecks(false);
    }

    private void SetAllPreviewChecks(bool value)
    {
        foreach (var box in _previewBoxes.Values.Where(b => b.IsEnabled))
            box.IsChecked = value;
        SaveSettings();
        UpdatePreviewStatus();
    }

    private void SortAvailability_Click(object? sender, RoutedEventArgs e)
    {
        var state = ActiveState;
        state.SortAvailability = state.SortAvailability == 0 ? 1 : state.SortAvailability == 1 ? 2 : 0;
        RenderPreview(state);
    }

    private void UpdateSortHeader(TabPreviewState state)
    {
        if (SortAvailabilityButton == null) return;
        SortAvailabilityButton.Content = state.SortAvailability switch
        {
            1 => "Availability ▼",
            2 => "Availability ▲",
            _ => "Availability"
        };
    }

    private void WantCheck_Changed(object? sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox box || box.Tag is not string key) return;
        var wanted = box.IsChecked == true;
        _wantSelections[key] = wanted;
        if (!_getSelections.ContainsKey(key) && _previewBoxes.TryGetValue(key, out var getBox) && getBox.IsEnabled)
            getBox.IsChecked = wanted;
        SaveSettings();
        UpdatePreviewStatus();
    }

    private void GetCheck_Changed(object? sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox box || box.Tag is not string key || !box.IsEnabled) return;
        _getSelections[key] = box.IsChecked == true;
        SaveSettings();
        UpdatePreviewStatus();
    }

    private void RebuildCheck_Changed(object? sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox box || box.Tag is not string key || !box.IsEnabled) return;
        var allowed = box.IsChecked == true;
        _rebuildSelections[key] = allowed;
        var state = ActiveState;
        var item = state.Items.FirstOrDefault(i => i.Key == key);
        if (item != null && _previewBoxes.TryGetValue(key, out var getBox))
        {
            var available = IsItemAvailable(item);
            getBox.IsEnabled = available;
            getBox.IsChecked = available && (_getSelections.TryGetValue(key, out var saved) ? saved : IsWanted(item));
        }
        SaveSettings();
        UpdatePreviewStatus();
    }

    private bool IsWanted(PreviewItem item) =>
        !_wantSelections.TryGetValue(item.Key, out var saved) || saved;

    private bool IsRebuildAllowed(PreviewItem item) =>
        !_rebuildSelections.TryGetValue(item.Key, out var saved) || saved;

    private bool IsItemAvailable(PreviewItem item) =>
        item.Available && (!item.NeedsRebuild || IsRebuildAllowed(item));

    private bool IsItemChecked(PreviewItem item) =>
        IsItemAvailable(item) && (_getSelections.TryGetValue(item.Key, out var saved) ? saved : IsWanted(item));

    private void UpdatePreviewStatus()
    {
        var state = ActiveState;
        if (state.Items.Count == 0)
        {
            SetTabStatus(_activeTab, state.Loaded ? "No items" : "");
            return;
        }
        var getCount = state.Items.Count(IsItemChecked);
        var wantCount = state.Items.Count(IsWanted);
        var unavailable = state.Items.Count(i => !IsItemAvailable(i));
        SetTabStatus(_activeTab, unavailable > 0
            ? $"Get {getCount} / Want {wantCount} of {state.Items.Count}, {unavailable} unavailable"
            : $"Get {getCount} / Want {wantCount} of {state.Items.Count}");
    }

    private static string PreviewSignatureOf(DownloadOptions options) =>
        $"{options.SourceKind}|{options.SourceInput}|{options.McVersion}|{options.Loader}";

    private async void LoadList_Click(object? sender, RoutedEventArgs e)
    {
        await LoadPreviewAsync();
    }

    private async Task<bool> LoadPreviewAsync()
    {
        if (_busy) return false;
        var tab = _activeTab;
        if (tab == "Rebuild") return false;
        var state = GetTabState(tab);
        var options = BuildOptions(out var error);
        if (options == null)
        {
            AppendLog(error ?? "Invalid options");
            return false;
        }
        AuditAndRefreshTracker(options.ClientRoot, true, false);

        state.Items.Clear();
        state.SelectedKeys.Clear();
        state.ExcludedProjectIds.Clear();
        state.SelectionAnchor = null;
        state.Loaded = false;
        state.Signature = PreviewSignatureOf(options);
        state.EmptyText = "Load a list to choose mods before downloading";
        if (_activeTab == tab)
        {
            RenderPreview(state);
            SetTabStatus(tab, "Loading...");
            EmptyPreviewText.IsVisible = false;
        }
        SetLoadButtonsEnabled(false);

        try
        {
            if (options.SourceKind == SourceKind.Modpack)
            {
                state.Loaded = true;
                state.EmptyText = "Modpack source downloads all files listed in the pack";
                SetTabStatus(tab, "No preview for modpack - all pack files will be downloaded");
                if (_activeTab == tab)
                {
                    RenderPreview(state);
                    UpdatePreviewStatus();
                }
                return true;
            }

            var result = await Task.Run(async () =>
            {
                using var client = new ModrinthClient();
                var downloader = new ModDownloader(client);
                return await downloader.PreviewAsync(options, AppendLog);
            });

            foreach (var warning in result.Warnings) AppendLog($"! {warning}");
            state.Items.AddRange(result.Items);
            if (_addedItemsBySignature.TryGetValue(state.Signature, out var added))
            {
                foreach (var item in added)
                {
                    item.Removable = true;
                    if (state.Items.Any(i => i.Key == item.Key ||
                        (item.ProjectId != null && i.ProjectId == item.ProjectId))) continue;
                    state.Items.Add(item);
                }
            }
            state.Loaded = true;
            state.EmptyText = state.Items.Count == 0
                ? "No items found - check the source or warnings above"
                : "Load a list to choose mods before downloading";
            if (_activeTab == tab)
            {
                RenderPreview(state);
                UpdatePreviewStatus();
            }
            else
            {
                UpdateTabStatusFromState(tab, state);
            }
            return true;
        }
        catch (Exception ex)
        {
            AppendLog($"Preview error: {ex.Message}");
            SetTabStatus(tab, "Failed to load list");
            return false;
        }
        finally
        {
            SetLoadButtonsEnabled(!_busy);
        }
    }

    private void UpdateTabStatusFromState(string tab, TabPreviewState state)
    {
        if (state.Items.Count == 0)
        {
            SetTabStatus(tab, state.Loaded ? "No items" : "");
            return;
        }
        var getCount = state.Items.Count(IsItemChecked);
        var wantCount = state.Items.Count(IsWanted);
        var unavailable = state.Items.Count(i => !IsItemAvailable(i));
        SetTabStatus(tab, unavailable > 0
            ? $"Get {getCount} / Want {wantCount} of {state.Items.Count}, {unavailable} unavailable"
            : $"Get {getCount} / Want {wantCount} of {state.Items.Count}");
    }

    private void RenderPreview(TabPreviewState state)
    {
        PreviewList.Children.Clear();
        _previewBoxes.Clear();
        _wantBoxes.Clear();
        _previewRowBorders.Clear();
        _previewRowBaseBrushes.Clear();
        _rebuiltTexts.Clear();
        _previewGeneration++;
        var generation = _previewGeneration;

        IEnumerable<PreviewItem> ordered = state.Items;
        if (state.SortAvailability == 1)
            ordered = state.Items.OrderByDescending(i => i.Available).ThenBy(i => i.Title);
        else if (state.SortAvailability == 2)
            ordered = state.Items.OrderBy(i => i.Available).ThenBy(i => i.Title);
        var orderedItems = ordered.ToList();

        for (var rowIndex = 0; rowIndex < orderedItems.Count; rowIndex++)
        {
            var item = orderedItems[rowIndex];
            var wanted = IsWanted(item);
            var rebuildAllowed = IsRebuildAllowed(item);
            var itemAvailable = IsItemAvailable(item);
            var get = IsItemChecked(item);
            var detail = string.IsNullOrWhiteSpace(item.Detail) || item.Detail == item.Title ? "" : $" - {item.Detail}";

            var wantBox = new CheckBox
            {
                Classes = { "rowCheck" },
                IsChecked = wanted,
                Tag = item.Key
            };
            ToolTip.SetTip(wantBox, "Want in my perfect modpack (saved target)");
            wantBox.IsCheckedChanged += WantCheck_Changed;
            _wantBoxes[item.Key] = wantBox;

            var getBox = new CheckBox
            {
                Classes = { "rowCheck" },
                IsChecked = get,
                IsEnabled = itemAvailable,
                Tag = item.Key
            };
            ToolTip.SetTip(getBox, itemAvailable
                ? "Download this run"
                : item.Available && item.NeedsRebuild && !rebuildAllowed
                    ? "Rebuild toggle is off for this mod"
                    : "Unavailable for current version/loader");
            getBox.IsCheckedChanged += GetCheck_Changed;
            _previewBoxes[item.Key] = getBox;

            var rebuildBox = new CheckBox
            {
                Classes = { "rowCheck" },
                IsChecked = item.NeedsRebuild && rebuildAllowed,
                IsEnabled = item.NeedsRebuild,
                Tag = item.Key
            };
            ToolTip.SetTip(rebuildBox, item.NeedsRebuild
                ? $"Allow auto rebuild for this mod (patch MC metadata and track the jar)"
                : "Rebuild not needed");
            rebuildBox.IsCheckedChanged += RebuildCheck_Changed;

            var rebuiltText = new TextBlock
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            ApplyRebuiltText(rebuiltText, item);
            _rebuiltTexts[item.Key] = rebuiltText;

            var fallbackText = item.Kind switch
            {
                "resourcepack" => "🎨",
                "shader" => "✨",
                "modpack" => "📦",
                _ => "🧩"
            };
            var iconContent = new TextBlock
            {
                Text = fallbackText,
                FontSize = 14,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            var iconBox = new Border
            {
                Width = 24,
                Height = 24,
                CornerRadius = new CornerRadius(6),
                ClipToBounds = true,
                Background = new SolidColorBrush(Color.Parse("#2D3A4A")),
                Child = iconContent,
                VerticalAlignment = VerticalAlignment.Center
            };
            if (!string.IsNullOrWhiteSpace(item.IconUrl))
                _ = LoadIconAsync(iconBox, item.IconUrl, generation);

            var label = new TextBlock
            {
                Text = $"{item.Title} [{item.Kind}]{detail}{(item.Removable ? " [added]" : "")}",
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 1
            };
            ToolTip.SetTip(label, label.Text);
            var content = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("Auto,*"),
                VerticalAlignment = VerticalAlignment.Center,
                ClipToBounds = true
            };
            Grid.SetColumn(iconBox, 0);
            content.Children.Add(iconBox);
            Grid.SetColumn(label, 1);
            label.Margin = new Avalonia.Thickness(7, 0, 0, 0);
            content.Children.Add(label);

            var availability = new TextBlock
            {
                Text = item.Availability,
                Foreground = new SolidColorBrush(Color.Parse(item.NeedsRebuild ? "#F1C40F" : item.Available ? "#7BC67E" : "#E06C75")),
                FontSize = 10,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Avalonia.Thickness(6, 0, 4, 0),
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 1
            };
            var availabilityTip = item.NeedsRebuild
                ? $"{item.Availability}\nAuto rebuild {(ChkAutoRebuild.IsChecked == true ? "will patch and track this jar on download" : "is off")}"
                : item.Availability;
            ToolTip.SetTip(availability, availabilityTip);

            var row = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("34,34,*,54,58,170"),
                ClipToBounds = false
            };
            row.Children.Add(wantBox);
            Grid.SetColumn(getBox, 1);
            row.Children.Add(getBox);
            Grid.SetColumn(content, 2);
            row.Children.Add(content);
            Grid.SetColumn(rebuildBox, 3);
            row.Children.Add(rebuildBox);
            Grid.SetColumn(rebuiltText, 4);
            row.Children.Add(rebuiltText);
            Grid.SetColumn(availability, 5);
            row.Children.Add(availability);

            var baseBrush = item.Removable ? AddedRowBrush : SourceRowBrush;
            var rowBorder = new Border
            {
                Tag = item.Key,
                Background = state.SelectedKeys.Contains(item.Key) ? SelectedRowBrush : baseBrush,
                BorderBrush = SeparatorBrush,
                BorderThickness = new Avalonia.Thickness(0, 0, 0, rowIndex < orderedItems.Count - 1 ? 1 : 0),
                Padding = new Avalonia.Thickness(0, 1, 0, 2),
                ClipToBounds = false,
                Child = row
            };
            rowBorder.PointerPressed += PreviewRow_PointerPressed;
            _previewRowBorders[item.Key] = rowBorder;
            _previewRowBaseBrushes[item.Key] = baseBrush;
            PreviewList.Children.Add(rowBorder);
        }
        UpdateSortHeader(state);
        EmptyPreviewText.Text = state.EmptyText;
        EmptyPreviewText.IsVisible = state.Items.Count == 0;
        UpdateRemoveSelectedButton(state);
    }

    private void ApplyRebuiltText(TextBlock text, PreviewItem item)
    {
        var mc = McVersionBox.Text?.Trim();
        text.Text = item.NeedsRebuild ? (item.Rebuilt ? "Yes" : "No") : "—";
        text.Foreground = new SolidColorBrush(Color.Parse(item.NeedsRebuild ? (item.Rebuilt ? "#7BC67E" : "#9A9A9A") : "#666666"));
        text.FontSize = 10;
        text.FontWeight = item.Rebuilt ? FontWeight.SemiBold : FontWeight.Normal;
        ToolTip.SetTip(text, item.NeedsRebuild
            ? item.Rebuilt
                ? $"Already rebuilt and tracked for MC {mc}"
                : $"Not rebuilt for MC {mc} yet"
            : "Rebuild not needed");
    }

    private void RefreshPreviewRebuiltState(string root)
    {
        var mc = McVersionBox.Text?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(root) || mc.Length == 0) return;
        foreach (var state in _tabStates.Values)
        {
            foreach (var item in state.Items)
            {
                if (!item.NeedsRebuild || string.IsNullOrWhiteSpace(item.RebuildFile)) continue;
                var destination = Path.Combine(root, "mods", item.RebuildFile!);
                item.Rebuilt = ModDownloader.IsTrackedPatched(destination, root, mc);
            }
        }
        foreach (var item in ActiveState.Items)
        {
            if (!item.NeedsRebuild) continue;
            if (_rebuiltTexts.TryGetValue(item.Key, out var text))
                ApplyRebuiltText(text, item);
        }
    }

    private static bool IsInsideCheckBox(object? source)
    {
        var visual = source as Visual;
        while (visual != null)
        {
            if (visual is CheckBox) return true;
            visual = visual.GetVisualParent();
        }
        return false;
    }

    private void PreviewRow_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Border { Tag: string key } border) return;
        if (!e.GetCurrentPoint(border).Properties.IsLeftButtonPressed) return;
        if (IsInsideCheckBox(e.Source)) return;
        var state = ActiveState;
        var orderedKeys = PreviewList.Children.OfType<Border>()
            .Select(b => b.Tag as string)
            .Where(k => k != null)
            .Cast<string>()
            .ToList();
        var ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        if (shift && state.SelectionAnchor != null &&
            orderedKeys.Contains(state.SelectionAnchor) && orderedKeys.Contains(key))
        {
            var a = orderedKeys.IndexOf(state.SelectionAnchor);
            var b = orderedKeys.IndexOf(key);
            if (a > b) (a, b) = (b, a);
            if (!ctrl) state.SelectedKeys.Clear();
            for (var i = a; i <= b; i++) state.SelectedKeys.Add(orderedKeys[i]);
        }
        else if (ctrl)
        {
            if (!state.SelectedKeys.Add(key)) state.SelectedKeys.Remove(key);
            state.SelectionAnchor = key;
        }
        else
        {
            state.SelectedKeys.Clear();
            state.SelectedKeys.Add(key);
            state.SelectionAnchor = key;
        }
        UpdateRowSelectionVisuals(state);
        e.Handled = true;
    }

    private void UpdateRowSelectionVisuals(TabPreviewState state)
    {
        foreach (var pair in _previewRowBorders)
            pair.Value.Background = state.SelectedKeys.Contains(pair.Key)
                ? SelectedRowBrush
                : _previewRowBaseBrushes.TryGetValue(pair.Key, out var baseBrush) ? baseBrush : SourceRowBrush;
        UpdateRemoveSelectedButton(state);
    }

    private void UpdateRemoveSelectedButton(TabPreviewState state)
    {
        if (RemoveSelectedButton == null) return;
        RemoveSelectedButton.IsEnabled = state.SelectedKeys.Count > 0;
        RemoveSelectedButton.Content = state.SelectedKeys.Count > 0
            ? $"Remove selected ({state.SelectedKeys.Count})"
            : "Remove selected (Delete)";
    }

    private void RemoveSelected_Click(object? sender, RoutedEventArgs e)
    {
        if (_busy) return;
        DeleteSelectedItems(ActiveState);
    }

    private void Window_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Delete or Key.Back)) return;
        if (_activeTab == "Rebuild") return;
        if (FocusManager?.GetFocusedElement() is TextBox) return;
        var state = ActiveState;
        if (state.SelectedKeys.Count == 0) return;
        DeleteSelectedItems(state);
        e.Handled = true;
    }

    private void DeleteSelectedItems(TabPreviewState state)
    {
        if (state.SelectedKeys.Count == 0) return;
        var selected = state.SelectedKeys.ToHashSet();
        var removed = new List<PreviewItem>();
        foreach (var item in state.Items.Where(i => selected.Contains(i.Key)).ToList())
        {
            removed.Add(item);
            state.Items.Remove(item);
            if (item.Removable)
            {
                if (_addedItemsBySignature.TryGetValue(state.Signature, out var added))
                    added.RemoveAll(i => i.Key == item.Key);
            }
            else if (!string.IsNullOrWhiteSpace(item.ProjectId))
            {
                state.ExcludedProjectIds.Add(item.ProjectId);
            }
        }
        state.SelectedKeys.Clear();
        state.SelectionAnchor = null;
        if (removed.Count == 0) return;
        RenderPreview(state);
        UpdatePreviewStatus();
        SaveSettings();
        var names = string.Join(", ", removed.Take(5).Select(i => i.Title));
        AppendLog($"- Removed {removed.Count} item(s): {names}{(removed.Count > 5 ? ", ..." : "")}");
    }

    private async Task LoadIconAsync(Border iconBox, string url, int generation)
    {
        try
        {
            Bitmap? bitmap;
            lock (IconCache)
            {
                IconCache.TryGetValue(url, out bitmap);
            }
            if (bitmap == null)
            {
                var bytes = await IconHttp.GetByteArrayAsync(url);
                using var stream = new MemoryStream(bytes);
                bitmap = new Bitmap(stream);
                lock (IconCache) IconCache[url] = bitmap;
            }
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (generation != _previewGeneration) return;
                iconBox.Child = new Image
                {
                    Source = bitmap,
                    Width = 24,
                    Height = 24,
                    Stretch = Stretch.UniformToFill
                };
            });
        }
        catch { }
    }

    private static string ModeFromIndex(int index) => index switch
    {
        1 => AutoRebuildModes.Major,
        0 => AutoRebuildModes.Any,
        _ => AutoRebuildModes.Minor
    };

    private static int ModeIndex(string? mode) => AutoRebuildModes.Normalize(mode) switch
    {
        AutoRebuildModes.Any => 0,
        AutoRebuildModes.Major => 1,
        _ => 2
    };

    private async void Settings_Click(object? sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var autoRebuild = new CheckBox
        {
            Content = "Auto rebuild mods (preview + download + patch jars)",
            IsChecked = ChkAutoRebuild.IsChecked == true
        };
        var wrongFolderWarning = new CheckBox
        {
            Content = "Warn about wrong client root folders",
            IsChecked = _wrongFolderWarning
        };
        var modeCombo = new ComboBox
        {
            ItemsSource = new[] { "Any compatible build", "Major line only (26.*)", "Minor line only (26.4.*) [default]" },
            SelectedIndex = ModeIndex(_autoRebuildMode),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var save = new Button { Content = "Save", Width = 90, Classes = { "accent" }, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Avalonia.Thickness(0, 0, 8, 0) };
        var cancel = new Button { Content = "Cancel", Width = 90, HorizontalAlignment = HorizontalAlignment.Right };
        var dialog = new DarkDialogWindow
        {
            Title = "Settings",
            Width = 480,
            Height = 350,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = new SolidColorBrush(Color.Parse("#252526")),
            Foreground = new SolidColorBrush(Color.Parse("#E6E6E6")),
            FontSize = 12
        };
        save.Click += (_, _) => dialog.Close(true);
        cancel.Click += (_, _) => dialog.Close(false);
        dialog.Content = new StackPanel
        {
            Margin = new Avalonia.Thickness(18),
            Spacing = 10,
            Children =
            {
                new TextBlock { Text = "AUTO REBUILD", Foreground = new SolidColorBrush(Color.Parse("#9A9A9A")), FontSize = 10, FontWeight = FontWeight.SemiBold },
                autoRebuild,
                new TextBlock { Text = "AUTO BUILD MODE", Foreground = new SolidColorBrush(Color.Parse("#9A9A9A")), FontSize = 10, FontWeight = FontWeight.SemiBold, Margin = new Avalonia.Thickness(0, 8, 0, 0) },
                modeCombo,
                new TextBlock
                {
                    Text = "Default is minor (26.4.*). Major matches 26.* for target 26.4.1; any keeps the old fallback to any compatible build.",
                    Foreground = new SolidColorBrush(Color.Parse("#8A8A8A")),
                    FontSize = 10,
                    TextWrapping = TextWrapping.Wrap
                },
                new TextBlock { Text = "SAFETY", Foreground = new SolidColorBrush(Color.Parse("#9A9A9A")), FontSize = 10, FontWeight = FontWeight.SemiBold, Margin = new Avalonia.Thickness(0, 8, 0, 0) },
                wrongFolderWarning,
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Margin = new Avalonia.Thickness(0, 12, 0, 0),
                    Children = { save, cancel }
                }
            }
        };
        if (await dialog.ShowDialog<bool>(this) != true) return;
        ChkAutoRebuild.IsChecked = autoRebuild.IsChecked == true;
        _wrongFolderWarning = wrongFolderWarning.IsChecked == true;
        _autoRebuildMode = ModeFromIndex(modeCombo.SelectedIndex);
        UpdateRootWarning(RootBox.Text?.Trim() ?? "");
        SaveSettings();
        AppendLog($"Settings saved: auto rebuild {(ChkAutoRebuild.IsChecked == true ? "on" : "off")}, mode {AutoRebuildModes.Display(_autoRebuildMode)}, wrong folder warning {(_wrongFolderWarning ? "on" : "off")}");
        if (_tabStates.Values.Any(s => s.Loaded)) AppendLog("Reload the list to refresh rebuild availability with the new settings.");
        AuditAndRefreshTracker(RootBox.Text?.Trim() ?? "", true, false);
    }

    private async void AddModBox_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        await AddModAsync();
    }

    private async void AddMod_Click(object? sender, RoutedEventArgs e)
    {
        await AddModAsync();
    }

    private async Task AddModAsync()
    {
        if (_busy) return;
        var raw = AddModBox.Text?.Trim() ?? "";
        if (raw.Length == 0) return;
        var options = BuildOptions(out var error);
        if (options == null)
        {
            AppendLog(error ?? "Invalid options");
            return;
        }
        var state = ActiveState;
        var tab = _activeTab;
        if (!state.Loaded)
        {
            AppendLog("Load the source list first, then add a mod to it.");
            return;
        }
        var input = raw;
        var match = System.Text.RegularExpressions.Regex.Match(raw, @"modrinth\.com/(?:mod|project)/([^/?#\s]+)");
        if (match.Success) input = match.Groups[1].Value;
        AddModButton.IsEnabled = false;
        try
        {
            var item = await Task.Run(async () =>
            {
                using var client = new ModrinthClient();
                ModProject? project;
                try { project = await client.GetProjectAsync(input); }
                catch (ModrinthNotFoundException)
                {
                    project = await client.FindProjectAsync(input, options.McVersion, options.Loader);
                }
                if (project == null) return null;
                var previewItem = new PreviewItem
                {
                    Key = project.Id,
                    ProjectId = project.Id,
                    Title = project.Title,
                    Slug = project.Slug,
                    Kind = project.ProjectType,
                    IconUrl = project.IconUrl,
                    Detail = "added manually",
                    Removable = true
                };
                var downloader = new ModDownloader(client);
                await downloader.FillAvailabilityAsync(new List<PreviewItem> { previewItem }, options, CancellationToken.None);
                return previewItem;
            });
            if (item == null)
            {
                AppendLog($"Mod not found: {raw}");
                return;
            }
            if (!state.Items.Any(i => i.Key == item.Key ||
                (item.ProjectId != null && i.ProjectId == item.ProjectId)))
            {
                AppendLog($"{item.Title} is already in the list");
                return;
            }
            if (!_addedItemsBySignature.TryGetValue(state.Signature, out var added))
            {
                added = new List<PreviewItem>();
                _addedItemsBySignature[state.Signature] = added;
            }
            added.Add(item);
            state.Items.Add(item);
            if (!string.IsNullOrWhiteSpace(item.ProjectId))
                state.ExcludedProjectIds.Remove(item.ProjectId);
            state.ExcludedProjectIds.Remove(item.Key);
            if (_activeTab == tab)
            {
                AddModBox.Text = "";
                RenderPreview(state);
                UpdatePreviewStatus();
            }
            else
            {
                UpdateTabStatusFromState(tab, state);
            }
            AppendLog($"+ Added {item.Title} [{item.Kind}] ({item.Availability})");
        }
        catch (Exception ex)
        {
            AppendLog($"Add mod failed: {ex.Message}");
        }
        finally
        {
            AddModButton.IsEnabled = !_busy;
        }
    }

    private async void ImportTarget_Click(object? sender, RoutedEventArgs e)
    {
        ManageItemsButton.Flyout?.Hide();
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Import target modpack",
                AllowMultiple = false,
                FileTypeFilter = new[]
                {
                    new FilePickerFileType("Target modpack") { Patterns = new[] { "*.json", "*.targetpack.json" } },
                    FilePickerFileTypes.All
                }
            });
            var path = files.FirstOrDefault()?.TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(path)) return;
            var pack = TargetPack.Load(path);
            var count = 0;
            foreach (var entry in pack.Mods)
            {
                if (string.IsNullOrWhiteSpace(entry.Key)) continue;
                _wantSelections[entry.Key] = true;
                _targetCatalog[entry.Key] = entry;
                count++;
            }
            SaveSettings();
            if (ActiveState.Loaded) RenderPreview(ActiveState);
            UpdatePreviewStatus();
            AppendLog($"+ Imported {count} tracked mod(s) from {Path.GetFileName(path)} (pack MC {pack.McVersion}, {pack.Loader})");
        }
        catch (Exception ex)
        {
            AppendLog($"Import target pack failed: {ex.Message}");
        }
    }

    private async void ExportTarget_Click(object? sender, RoutedEventArgs e)
    {
        ManageItemsButton.Flyout?.Hide();
        try
        {
            var pack = BuildTargetPack();
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Export target modpack",
                SuggestedFileName = "target-modpack.json",
                DefaultExtension = "json",
                FileTypeChoices = new[]
                {
                    new FilePickerFileType("Target modpack") { Patterns = new[] { "*.json" } }
                }
            });
            var path = file?.TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(path)) return;
            pack.Save(path);
            AppendLog($"+ Exported {pack.Mods.Count} tracked mod(s) to {path}");
        }
        catch (Exception ex)
        {
            AppendLog($"Export target pack failed: {ex.Message}");
        }
    }

    private void CatalogPreviewItems()
    {
        foreach (var item in _tabStates.Values.SelectMany(s => s.Items))
        {
            _targetCatalog[item.Key] = new TargetPackEntry
            {
                Key = item.Key,
                ProjectId = item.ProjectId,
                Slug = item.Slug,
                Title = item.Title,
                Kind = item.Kind
            };
        }
    }

    private TargetPack BuildTargetPack()
    {
        CatalogPreviewItems();
        var wantedKeys = new HashSet<string>();
        foreach (var pair in _wantSelections)
        {
            if (pair.Value) wantedKeys.Add(pair.Key);
        }
        foreach (var key in _targetCatalog.Keys)
        {
            if (!_wantSelections.TryGetValue(key, out var wanted) || wanted) wantedKeys.Add(key);
        }
        var pack = new TargetPack
        {
            McVersion = McVersionBox.Text?.Trim() ?? "",
            Loader = Loaders.Normalize(LoaderCombo.SelectedItem?.ToString() ?? Loaders.Fabric),
            ExportedUtc = DateTime.UtcNow.ToString("o")
        };
        foreach (var key in wantedKeys.OrderBy(k => k))
        {
            if (_targetCatalog.TryGetValue(key, out var entry)) pack.Mods.Add(entry);
            else pack.Mods.Add(new TargetPackEntry { Key = key });
        }
        return pack;
    }

    private void DisposeWatchers()
    {
        foreach (var watcher in _watchers)
        {
            try
            {
                watcher.EnableRaisingEvents = false;
                watcher.Dispose();
            }
            catch { }
        }
        _watchers.Clear();
    }

    private void WatchDirectory(string dir, bool includeSubdirs, string filter)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return;
            var watcher = new FileSystemWatcher(dir)
            {
                IncludeSubdirectories = includeSubdirs,
                Filter = filter,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName |
                               NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime
            };
            FileSystemEventHandler handler = (_, _) => OnWatchedChange();
            RenamedEventHandler renamed = (_, _) => OnWatchedChange();
            watcher.Changed += handler;
            watcher.Created += handler;
            watcher.Deleted += handler;
            watcher.Renamed += renamed;
            watcher.Error += (_, _) => OnWatchedChange();
            watcher.EnableRaisingEvents = true;
            _watchers.Add(watcher);
        }
        catch { }
    }

    private void OnWatchedChange()
    {
        if (_closing) return;
        ScheduleAudit();
    }

    private void ScheduleAudit()
    {
        if (_closing) return;
        CancellationToken token;
        lock (_debounceLock)
        {
            _auditDebounceCts?.Cancel();
            _auditDebounceCts?.Dispose();
            _auditDebounceCts = new CancellationTokenSource();
            token = _auditDebounceCts.Token;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(350, token).ConfigureAwait(false);
            }
            catch
            {
                return;
            }
            try
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_closing || _busy) return;
                    var root = RootBox.Text?.Trim() ?? "";
                    ConfigureWatcher(root);
                    AuditAndRefreshTracker(root, true, false);
                    RefreshPreviewRebuiltState(root);
                });
            }
            catch { }
        });
    }

    private void ScheduleRootDebounce()
    {
        if (_closing) return;
        CancellationToken token;
        lock (_debounceLock)
        {
            _rootDebounceCts?.Cancel();
            _rootDebounceCts?.Dispose();
            _rootDebounceCts = new CancellationTokenSource();
            token = _rootDebounceCts.Token;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(450, token).ConfigureAwait(false);
            }
            catch
            {
                return;
            }
            try
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_closing) return;
                    var root = RootBox.Text?.Trim() ?? "";
                    UpdateRootWarning(root);
                    ConfigureWatcher(root);
                    AuditAndRefreshTracker(root, true, false);
                });
            }
            catch { }
        });
    }

    private void ConfigureWatcher(string root)
    {
        DisposeWatchers();
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) return;
        WatchDirectory(root, false, "*");
        WatchDirectory(Path.Combine(root, "mods"), true, "*.jar");
        WatchDirectory(Path.Combine(root, "resourcepacks"), true, "*");
        WatchDirectory(Path.Combine(root, "shaders"), true, "*");
        WatchDirectory(Path.Combine(root, "modified_mods"), true, "*");
    }

    private void AuditAndRefreshTracker(string root, bool logWarnings, bool forceLog)
    {
        if (TrackedList == null) return;
        root = root?.Trim() ?? "";
        if (root.Length == 0 || !Directory.Exists(root))
        {
            TrackedList.Children.Clear();
            if (TrackedSummaryText != null) TrackedSummaryText.Text = "";
            SetRebuildBadge(0);
            _lastAuditWarnings = "";
            return;
        }
        var audit = JarVersionPatcher.AuditTracker(root);
        var records = JarVersionPatcher.LoadTracker(root);
        PopulateTrackedList(root, records, audit);
        var key = root + "\n" + string.Join("\n", audit.Warnings);
        if (logWarnings && audit.Warnings.Count > 0 && (forceLog || !key.Equals(_lastAuditWarnings, StringComparison.Ordinal)))
        {
            foreach (var warning in audit.Warnings) AppendLog(warning);
        }
        _lastAuditWarnings = key;
    }

    private async void BrowseJar_Click(object? sender, RoutedEventArgs e)
    {
        var options = new FilePickerOpenOptions
        {
            Title = "Select mod jar",
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("Mod jar") { Patterns = new[] { "*.jar" } },
                FilePickerFileTypes.All
            }
        };
        var files = await StorageProvider.OpenFilePickerAsync(options);
        var path = files.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(path)) JarPathBox.Text = path;
    }

    private async void PatchJar_Click(object? sender, RoutedEventArgs e)
    {
        var jar = JarPathBox.Text?.Trim().Trim('"') ?? "";
        if (jar.Length == 0 || !File.Exists(jar))
        {
            AppendLog("Select an existing mod jar first.");
            PatchStatusText.Text = "Select a jar";
            return;
        }
        var targetMc = PatchedMcBox.Text?.Trim() ?? "";
        if (targetMc.Length == 0) targetMc = McVersionBox.Text?.Trim() ?? "";
        if (targetMc.Length == 0)
        {
            AppendLog("Enter a target Minecraft version for patching.");
            PatchStatusText.Text = "Enter target MC";
            return;
        }
        var root = RootBox.Text?.Trim() ?? "";
        if (root.Length == 0) root = Environment.CurrentDirectory;

        PatchJarButton.IsEnabled = false;
        PatchStatusText.Text = "Patching...";
        try
        {
            var result = await Task.Run(() => JarVersionPatcher.Patch(jar, root, targetMc));
            AppendLog($"+ Patched {result.Record.File} for MC {targetMc}");
            foreach (var change in result.Changes) AppendLog($"    {change}");
            AppendLog($"    backup: {result.BackupPath}");
            AppendLog($"    tracker: {JarVersionPatcher.TrackerPath(root)}");
            PatchStatusText.Text = $"{result.Record.File} patched for MC {targetMc} (tracked)";
            SaveSettings();
            ConfigureWatcher(root);
            AuditAndRefreshTracker(root, true, false);
        }
        catch (Exception ex)
        {
            AppendLog($"Patch failed: {ex.Message}");
            PatchStatusText.Text = "Patch failed";
        }
        finally
        {
            PatchJarButton.IsEnabled = !_busy;
        }
    }

    private void RefreshTracked_Click(object? sender, RoutedEventArgs e)
    {
        var root = RootBox.Text?.Trim() ?? "";
        ConfigureWatcher(root);
        AuditAndRefreshTracker(root, true, true);
        RefreshPreviewRebuiltState(root);
    }

    private void SetRebuildBadge(int warningCount)
    {
        if (RebuildTabItem == null) return;
        RebuildTabItem.Content = warningCount > 0 ? $"Rebuild  (! {warningCount})" : "Rebuild";
        RebuildTabItem.Foreground = new SolidColorBrush(Color.Parse(warningCount > 0 ? "#F1C40F" : "#C8C8C8"));
    }

    private void PopulateTrackedList(string root, List<PatchRecord> records, TrackerAuditResult audit)
    {
        TrackedList.Children.Clear();
        TrackedSummaryText.Text = records.Count == 0 && audit.Warnings.Count == 0
            ? ""
            : $"{records.Count} tracked, {audit.Warnings.Count} warning(s)";
        SetRebuildBadge(audit.Warnings.Count);
        if (records.Count == 0 && audit.Warnings.Count == 0)
        {
            TrackedList.Children.Add(new TextBlock
            {
                Text = "No patched mods tracked yet",
                Foreground = new SolidColorBrush(Color.Parse("#777777")),
                FontSize = 10
            });
            return;
        }
        foreach (var warning in audit.Warnings)
        {
            TrackedList.Children.Add(new TextBlock
            {
                Text = warning,
                Foreground = new SolidColorBrush(Color.Parse("#F1C40F")),
                FontSize = 10,
                TextWrapping = TextWrapping.Wrap
            });
        }
        foreach (var record in records.OrderBy(r => r.File).ThenBy(r => r.SourceJar))
        {
            var jarPath = string.IsNullOrWhiteSpace(record.SourceJar)
                ? Path.Combine(root, "mods", record.File)
                : record.SourceJar;
            var exists = File.Exists(jarPath);
            var backupPath = JarVersionPatcher.BackupPathFor(root, record);
            var original = record.OriginalSha1.Length >= 8 ? record.OriginalSha1[..8] : record.OriginalSha1;
            var patched = record.PatchedSha1.Length >= 8 ? record.PatchedSha1[..8] : record.PatchedSha1;
            var text = new TextBlock
            {
                Text = $"{(exists ? "✓" : "✗")} {record.File}  MC {record.TargetMcVersion}  {original}→{patched}{(exists ? "" : "  [missing]")}",
                Foreground = new SolidColorBrush(Color.Parse(exists ? "#C8C8C8" : "#E06C75")),
                FontSize = 10,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            ToolTip.SetTip(text, $"Source: {jarPath}\nOriginal: {record.OriginalSha1}\nPatched: {record.PatchedSha1}\nTarget MC: {record.TargetMcVersion}\nChanged: {string.Join(", ", record.ChangedEntries)}\nBackup: {backupPath}{(File.Exists(backupPath) ? "" : " [missing]")}");
            TrackedList.Children.Add(text);
        }
    }

    private void ApplySelectionToOptions(DownloadOptions options)
    {
        var state = ActiveState;
        if (!state.Loaded) return;
        if (state.Items.Count > 0)
        {
            var checkedKeys = state.Items
                .Where(IsItemChecked)
                .Select(i => i.Key)
                .ToHashSet();
            var projectItems = state.Items.Where(i => i.ProjectId != null).ToList();
            if (projectItems.Count > 0)
            {
                options.SelectedProjectIds = projectItems
                    .Where(i => checkedKeys.Contains(i.Key))
                    .Select(i => i.ProjectId!)
                    .ToHashSet();
                options.ExcludedProjectIds = projectItems
                    .Where(i => !checkedKeys.Contains(i.Key))
                    .Select(i => i.ProjectId!)
                    .ToHashSet();
            }
        }
        if (options.SourceKind is SourceKind.Excel or SourceKind.GoogleSheet)
        {
            options.SelectedRowKeys = state.Items
                .Where(IsItemChecked)
                .Select(i => i.Key)
                .Where(k => k.StartsWith("row:"))
                .ToHashSet();
        }
        if (state.Items.Count == 0 && state.ExcludedProjectIds.Count > 0)
            options.SelectedProjectIds = new HashSet<string>();
        if (state.ExcludedProjectIds.Count > 0)
        {
            options.ExcludedProjectIds ??= new HashSet<string>();
            foreach (var id in state.ExcludedProjectIds)
            {
                options.ExcludedProjectIds.Add(id);
                options.SelectedProjectIds?.Remove(id);
            }
        }
    }

    private void Cancel_Click(object? sender, RoutedEventArgs e)
    {
        _cts?.Cancel();
    }

    private async void Download_Click(object? sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var tab = _activeTab;
        var state = GetTabState(tab);
        var options = BuildOptions(out var error);
        if (options == null)
        {
            AppendLog(error ?? "Invalid options");
            return;
        }
        AuditAndRefreshTracker(options.ClientRoot, true, false);

        if (options.SourceKind != SourceKind.Modpack)
        {
            if (!state.Loaded || state.Signature != PreviewSignatureOf(options))
            {
                if (await LoadPreviewAsync())
                {
                    AppendLog("Review the mods list, check/uncheck items, then press Download again.");
                    return;
                }
                return;
            }
            ApplySelectionToOptions(options);
            var selectedCount = options.SelectedProjectIds?.Count ?? options.SelectedRowKeys?.Count ?? 0;
            if ((options.SelectedProjectIds != null || options.SelectedRowKeys != null) && selectedCount == 0)
            {
                AppendLog("No mods checked - check at least one item or load the list again.");
                return;
            }
        }

        var cleanTargets = new List<string>();
        if (options.DownloadMods && options.CleanMods) cleanTargets.Add(options.ModsDir);
        if (options.DownloadResourcepacks && options.CleanResourcepacks) cleanTargets.Add(options.ResourcepacksDir);
        if (options.DownloadShaders && options.CleanShaders) cleanTargets.Add(options.ShadersDir);
        var rootReport = ClientRootValidator.Check(options);
        if (_wrongFolderWarning)
            foreach (var warning in rootReport.Warnings) AppendLog($"! Warning: {warning}");
        if (cleanTargets.Count > 0 && rootReport.BlocksClean)
        {
            foreach (var issue in rootReport.Issues) AppendLog($"! {issue}");
            AppendLog("Clean cancelled: client root looks wrong. Fix the client root folder or turn off Clean.");
            StatusText.Text = "Clean blocked: check client root";
            return;
        }
        if (cleanTargets.Count == 0 && _wrongFolderWarning)
        {
            foreach (var issue in rootReport.Issues) AppendLog($"! Warning: {issue}");
        }
        var confirmMessage = $"Client root: {options.ClientRoot}\n\nClean these folders before downloading? Existing files will be deleted:\n\n" + string.Join("\n", cleanTargets);
        if (options.DownloadMods && options.CleanMods)
        {
            var tracked = JarVersionPatcher.LoadTracker(options.ClientRoot);
            if (tracked.Count > 0)
            {
                AppendLog($"! {tracked.Count} patched mod(s) tracked; cleaning mods folder will remove patched jars");
                var names = tracked.Select(r => r.File).Distinct().Take(10).ToList();
                confirmMessage += $"\n\n{tracked.Count} patched/rebuilt mod(s) are tracked; cleaning mods removes their jars:\n" +
                                  string.Join("\n", names) +
                                  (tracked.Count > names.Count ? $"\n... and {tracked.Count - names.Count} more" : "");
            }
        }

        if (cleanTargets.Count > 0)
        {
            var confirmed = await ConfirmAsync(confirmMessage);
            if (!confirmed) return;
        }

        SaveSettings();
        _cts = new CancellationTokenSource();
        SetBusy(true);
        AppendLog($"Starting {tab} | Minecraft {options.McVersion} | {Loaders.Display(options.Loader)}");
        AppendLog(new string('-', 60));

        try
        {
            var summary = await Task.Run(async () =>
            {
                using var client = new ModrinthClient();
                var downloader = new ModDownloader(client);
                return await downloader.RunAsync(options, AppendLog, _cts.Token);
            });
            var rebuilt = summary.Rebuilt > 0 ? $", {summary.Rebuilt} rebuilt" : "";
            AppendLog($"Summary: {summary.Added} downloaded{rebuilt}, {summary.UpToDate} up to date, {summary.Skipped} skipped, {summary.Failed} failed");
            StatusText.Text = $"Done: {summary.Added} downloaded{rebuilt}, {summary.UpToDate} up to date, {summary.Failed} failed";
        }
        catch (OperationCanceledException)
        {
            AppendLog("Cancelled.");
            StatusText.Text = "Cancelled";
        }
        catch (Exception ex)
        {
            AppendLog($"Error: {ex.Message}");
            StatusText.Text = "Failed";
        }
        finally
        {
            _cts?.Dispose();
            _cts = null;
            SetBusy(false);
            SaveSettings();
            ConfigureWatcher(options.ClientRoot);
            AuditAndRefreshTracker(options.ClientRoot, true, false);
            RefreshPreviewRebuiltState(options.ClientRoot);
        }
    }

    private async Task<bool> ConfirmAsync(string message)
    {
        var dialog = new DarkDialogWindow
        {
            Title = "Confirm clean download",
            Width = 520,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse("#252526")),
            Foreground = new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse("#E6E6E6"))
        };
        var yes = new Button { Content = "Yes", Width = 90, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right, Margin = new Avalonia.Thickness(0, 0, 8, 0) };
        var no = new Button { Content = "No", Width = 90, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right };
        yes.Click += (_, _) => dialog.Close(true);
        no.Click += (_, _) => dialog.Close(false);
        dialog.Content = new StackPanel
        {
            Margin = new Avalonia.Thickness(18),
            Spacing = 14,
            Children =
            {
                new TextBlock { Text = message, TextWrapping = Avalonia.Media.TextWrapping.Wrap },
                new StackPanel
                {
                    Orientation = Avalonia.Layout.Orientation.Horizontal,
                    HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
                    Children = { yes, no }
                }
            }
        };
        return await dialog.ShowDialog<bool>(this);
    }

    private DownloadOptions BuildRootCheckOptions(string root) => new()
    {
        ClientRoot = root,
        DownloadMods = ChkMods.IsChecked == true,
        DownloadResourcepacks = ChkResourcepacks.IsChecked == true,
        DownloadShaders = ChkShaders.IsChecked == true,
        CleanMods = ChkCleanMods.IsChecked == true,
        CleanResourcepacks = ChkCleanResourcepacks.IsChecked == true,
        CleanShaders = ChkCleanShaders.IsChecked == true
    };

    private void UpdateRootWarning(string root)
    {
        if (RootWarningText == null) return;
        if (!_wrongFolderWarning || string.IsNullOrWhiteSpace(root))
        {
            RootWarningText.IsVisible = false;
            RootWarningText.Text = "";
            return;
        }
        var options = BuildRootCheckOptions(root.Trim());
        var report = ClientRootValidator.Check(options);
        var cleanTargets = ClientRootValidator.GetCleanTargets(options);
        var blocking = report.BlocksClean && cleanTargets.Count > 0;
        var lines = new List<string>();
        if (report.Issues.Count > 0 && blocking)
        {
            lines.Add("Wrong client root? Clean is blocked:");
            lines.AddRange(report.Issues);
        }
        else
        {
            lines.AddRange(report.Issues.Select(i => "Check client root: " + i));
        }
        lines.AddRange(report.Warnings);
        RootWarningText.Text = string.Join("\n", lines);
        RootWarningText.Foreground = new SolidColorBrush(Color.Parse(blocking ? "#E06C75" : "#F1C40F"));
        RootWarningText.IsVisible = lines.Count > 0;
    }

    private DownloadOptions? BuildOptions(out string? error)
    {
        error = null;
        var root = RootBox.Text?.Trim() ?? "";
        if (root.Length == 0) { error = "Select a client root folder first."; return null; }
        var mc = McVersionBox.Text?.Trim() ?? "";
        if (mc.Length == 0) { error = "Enter a Minecraft version first."; return null; }
        var loader = Loaders.Normalize(LoaderCombo.SelectedItem?.ToString() ?? Loaders.Fabric);

        var options = new DownloadOptions
        {
            McVersion = mc,
            Loader = loader,
            ClientRoot = root,
            DownloadMods = ChkMods.IsChecked == true,
            DownloadResourcepacks = ChkResourcepacks.IsChecked == true,
            DownloadShaders = ChkShaders.IsChecked == true,
            CleanMods = ChkCleanMods.IsChecked == true,
            CleanResourcepacks = ChkCleanResourcepacks.IsChecked == true,
            CleanShaders = ChkCleanShaders.IsChecked == true,
            WithDeps = ChkDeps.IsChecked == true,
            ReleasesOnly = ChkReleases.IsChecked == true,
            AutoRebuild = ChkAutoRebuild.IsChecked == true,
            AutoRebuildDownloads = ChkAutoRebuild.IsChecked == true,
            AutoRebuildMode = _autoRebuildMode
        };

        switch (_activeTab)
        {
            case "Collection":
                options.SourceKind = SourceKind.Collection;
                options.SourceInput = CollectionBox.Text?.Trim() ?? "";
                if (InputParser.ParseCollectionId(options.SourceInput) == null)
                {
                    error = "Enter a Modrinth collection link or id first.";
                    return null;
                }
                break;
            case "List":
                options.SourceKind = SourceKind.List;
                options.SourceInput = ListTextBox.Text ?? "";
                if (InputParser.ParseModrinthList(options.SourceInput).Count == 0)
                {
                    error = "Enter at least one mod in the list first.";
                    return null;
                }
                break;
            case "Modpack":
                options.SourceKind = SourceKind.Modpack;
                options.SourceInput = ReadUrlOrPath(ModpackBox.Text) ?? "";
                if (InputParser.ParseModpackLink(options.SourceInput) == null)
                {
                    error = "Enter a Modrinth modpack link first.";
                    return null;
                }
                break;
            case "Excel":
                options.SourceKind = SourceKind.Excel;
                options.SourceInput = ExcelBox.Text?.Trim().Trim('"') ?? "";
                if (!File.Exists(options.SourceInput))
                {
                    error = "Choose an existing .xlsx file first.";
                    return null;
                }
                break;
            case "Google Sheet":
                options.SourceKind = SourceKind.GoogleSheet;
                options.SourceInput = ReadUrlOrPath(SheetBox.Text) ?? "";
                if (InputParser.ParseGoogleSheetExportUrl(options.SourceInput) == null)
                {
                    error = "Enter a Google Sheets link first.";
                    return null;
                }
                break;
        }
        return options;
    }
}
