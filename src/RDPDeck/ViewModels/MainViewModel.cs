using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Input;
using RDPDeck.Core.Discovery;
using RDPDeck.Core.History;
using RDPDeck.Core.Launching;
using RDPDeck.Core.Models;
using RDPDeck.Core.Query;
using RDPDeck.Core.RdpFiles;
using RDPDeck.Core.Services;
using RDPDeck.Core.Storage;
using RDPDeck.Windows.Integration;

namespace RDPDeck.ViewModels;

public enum StatusSeverity
{
    Info,
    Warning,
    Error
}

public sealed class MainViewModel : ObservableObject
{
    private readonly ConfigStore _configStore;
    private readonly IRdcRegistryReader _registryReader;
    private readonly IRdpLauncher _launcher;
    private readonly WindowsStartupManager? _startupManager;
    private readonly Action<ThemePreference>? _applyTheme;
    private readonly RdcHistoryManager? _historyManager;
    private readonly IRdcHistoryBackupStore? _backupStore;
    private readonly IRdcProcessInspector? _processInspector;
    private readonly RdcDiscoveryService _discoveryService = new();
    private readonly RdpFileParser _rdpFileParser = new();
    private readonly ConfigPortabilityService _portabilityService = new();

    private RdpDeckConfig _config = new();
    private string _searchQuery = string.Empty;
    private string _statusMessage = string.Empty;
    private StatusSeverity _statusSeverity = StatusSeverity.Info;
    private bool _isStatusVisible;

    public MainViewModel(
        ConfigStore configStore,
        IRdcRegistryReader registryReader,
        IRdpLauncher launcher,
        WindowsStartupManager? startupManager = null,
        Action<ThemePreference>? applyTheme = null,
        RdcHistoryManager? historyManager = null,
        IRdcHistoryBackupStore? backupStore = null,
        IRdcProcessInspector? processInspector = null)
    {
        _configStore = configStore ?? throw new ArgumentNullException(nameof(configStore));
        _registryReader = registryReader ?? throw new ArgumentNullException(nameof(registryReader));
        _launcher = launcher ?? throw new ArgumentNullException(nameof(launcher));
        _startupManager = startupManager;
        _applyTheme = applyTheme;
        _historyManager = historyManager;
        _backupStore = backupStore;
        _processInspector = processInspector;

        Sections = [];
        Groups = [];
        HiddenConnections = [];
        DeletedExclusions = [];

        LaunchCommand = new RelayCommand<ConnectionTileViewModel>(tile =>
        {
            if (tile is not null) LaunchConnection(tile);
        });
        ToggleFavoriteCommand = new RelayCommand<ConnectionTileViewModel>(tile =>
        {
            if (tile is not null) ToggleFavorite(tile.Id);
        });
        DuplicateCommand = new RelayCommand<ConnectionTileViewModel>(tile =>
        {
            if (tile is not null) DuplicateConnection(tile.Id);
        });
        MoveUpCommand = new RelayCommand<ConnectionTileViewModel>(tile =>
        {
            if (tile is not null) MoveConnectionOrder(tile.Id, -1, tile.GroupId);
        });
        MoveDownCommand = new RelayCommand<ConnectionTileViewModel>(tile =>
        {
            if (tile is not null) MoveConnectionOrder(tile.Id, +1, tile.GroupId);
        });
        RemoveOrHideCommand = new RelayCommand<ConnectionTileViewModel>(tile =>
        {
            if (tile is not null) HideOrDeleteConnection(tile.Id);
        });
        RefreshCommand = new RelayCommand(RefreshHistory);
        ClearSearchCommand = new RelayCommand(() => SearchQuery = string.Empty);
        DismissStatusCommand = new RelayCommand(() => IsStatusVisible = false);
        SetGridViewCommand = new RelayCommand(() => ViewMode = ViewMode.Grid);
        SetListViewCommand = new RelayCommand(() => ViewMode = ViewMode.List);
    }

    public event Action? MinimizeRequested;

    public RdpDeckConfig Config => _config;
    public string ConfigDirectory => _configStore.ConfigDirectory;
    public string RdcHistoryBackupDirectory => _backupStore?.BackupDirectory ?? RdcHistoryBackupStore.GetDefaultBackupDirectory();

    public ObservableCollection<ConnectionSectionViewModel> Sections { get; }
    public ObservableCollection<ConnectionGroup> Groups { get; }
    public ObservableCollection<ConnectionProfile> HiddenConnections { get; }
    public ObservableCollection<DeletedDiscoveredExclusion> DeletedExclusions { get; }

    public ICommand LaunchCommand { get; }
    public ICommand ToggleFavoriteCommand { get; }
    public ICommand DuplicateCommand { get; }
    public ICommand MoveUpCommand { get; }
    public ICommand MoveDownCommand { get; }
    public ICommand RemoveOrHideCommand { get; }
    public ICommand RefreshCommand { get; }
    public ICommand ClearSearchCommand { get; }
    public ICommand DismissStatusCommand { get; }
    public ICommand SetGridViewCommand { get; }
    public ICommand SetListViewCommand { get; }

    public string SearchQuery
    {
        get => _searchQuery;
        set
        {
            if (SetProperty(ref _searchQuery, value ?? string.Empty))
            {
                OnPropertyChanged(nameof(HasSearchQuery));
                RebuildView();
            }
        }
    }

    public bool HasSearchQuery => !string.IsNullOrWhiteSpace(_searchQuery);

    public ViewMode ViewMode
    {
        get => _config.Preferences.ViewMode;
        set
        {
            if (_config.Preferences.ViewMode != value)
            {
                _config.Preferences.ViewMode = value;
                SaveConfigSafe();
                NotifyViewPreferenceChanged();
            }
        }
    }

    public bool IsGridView
    {
        get => ViewMode == ViewMode.Grid;
        set
        {
            if (value) ViewMode = ViewMode.Grid;
        }
    }

    public bool IsListView
    {
        get => ViewMode == ViewMode.List;
        set
        {
            if (value) ViewMode = ViewMode.List;
        }
    }

    public ConnectionSortBy SortBy
    {
        get => _config.Preferences.SortBy;
        set
        {
            if (_config.Preferences.SortBy != value)
            {
                _config.Preferences.SortBy = value;
                SaveConfigSafe();
                OnPropertyChanged();
                RebuildView();
            }
        }
    }

    public double TileWidth => _config.Preferences.TileSize switch
    {
        TileSizePreference.Small => 216,
        TileSizePreference.Large => 300,
        _ => 256
    };

    public double TileMinHeight => _config.Preferences.TileSize switch
    {
        TileSizePreference.Small => 96,
        TileSizePreference.Large => 126,
        _ => 110
    };

    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetProperty(ref _statusMessage, value);
    }

    public StatusSeverity StatusSeverity
    {
        get => _statusSeverity;
        private set
        {
            if (SetProperty(ref _statusSeverity, value))
            {
                OnPropertyChanged(nameof(IsInfoStatus));
                OnPropertyChanged(nameof(IsWarningStatus));
                OnPropertyChanged(nameof(IsErrorStatus));
            }
        }
    }

    public bool IsInfoStatus => StatusSeverity == StatusSeverity.Info;
    public bool IsWarningStatus => StatusSeverity == StatusSeverity.Warning;
    public bool IsErrorStatus => StatusSeverity == StatusSeverity.Error;

    public bool IsStatusVisible
    {
        get => _isStatusVisible;
        private set => SetProperty(ref _isStatusVisible, value);
    }

    public bool HasHiddenConnections => HiddenConnections.Count > 0;
    public int HiddenCount => HiddenConnections.Count;
    public bool HasDeletedExclusions => DeletedExclusions.Count > 0;
    public int DeletedExclusionCount => DeletedExclusions.Count;
    public bool HasHiddenOrExcludedConnections => HasHiddenConnections || HasDeletedExclusions;
    public int HiddenAndExcludedCount => HiddenCount + DeletedExclusionCount;
    public int VisibleConnectionCount => _config.Connections.Count(c => !c.IsHidden);
    public bool HasNoConnections => VisibleConnectionCount == 0 && !HasSearchQuery;
    public bool HasNoSearchMatches => VisibleConnectionCount > 0 && HasSearchQuery && Sections.All(s => s.Count == 0);

    public string ConnectionCountSummary
    {
        get
        {
            var visible = VisibleConnectionCount;
            var label = visible == 1 ? "1 connection" : $"{visible} connections";
            var extras = new List<string>();
            if (HiddenCount > 0) extras.Add($"{HiddenCount} hidden");
            if (DeletedExclusionCount > 0) extras.Add($"{DeletedExclusionCount} excluded");
            return extras.Count > 0 ? $"{label} · {string.Join(" · ", extras)}" : label;
        }
    }

    public void Initialize()
    {
        var loadResult = _configStore.Load();
        _config = loadResult.Config;

        // Sync LaunchAtSignIn preference with actual Windows Run key when available
        if (_startupManager is not null)
        {
            _config.Preferences.LaunchAtSignIn = _startupManager.IsEnabled();
        }

        _applyTheme?.Invoke(_config.Preferences.Theme);

        if (loadResult.WasCorrupted && !string.IsNullOrWhiteSpace(loadResult.WarningMessage))
        {
            ShowStatus(loadResult.WarningMessage, StatusSeverity.Warning);
        }

        if (_config.Preferences.AutoDiscoverRdcHistory)
        {
            var merge = RunDiscovery(showIfUnchanged: false);
            if (loadResult.WasMissing && merge.AddedCount > 0)
            {
                var noun = merge.AddedCount == 1 ? "connection" : "connections";
                ShowStatus($"Discovered {merge.AddedCount} {noun} from Windows Remote Desktop history.", StatusSeverity.Info);
            }
        }

        NotifyViewPreferenceChanged();
        RebuildView();
    }

    public void RefreshHistory()
    {
        var merge = RunDiscovery(showIfUnchanged: true);
        RebuildView();

        if (merge.AddedCount > 0 || merge.UpdatedCount > 0)
        {
            var parts = new List<string>();
            if (merge.AddedCount > 0) parts.Add($"{merge.AddedCount} added");
            if (merge.UpdatedCount > 0) parts.Add($"{merge.UpdatedCount} updated");
            ShowStatus($"Refreshed Windows RDC history ({string.Join(", ", parts)}).", StatusSeverity.Info);
        }
        else if (merge.SkippedInvalidCount > 0)
        {
            ShowStatus($"RDC history refreshed. No new connections found ({merge.SkippedInvalidCount} invalid entries skipped).", StatusSeverity.Warning);
        }
        else
        {
            ShowStatus("Windows RDC history is up to date.", StatusSeverity.Info);
        }
    }

    public LaunchResult LaunchConnection(ConnectionTileViewModel tile)
    {
        ArgumentNullException.ThrowIfNull(tile);

        var result = _launcher.Launch(tile.Profile);
        if (result.Launched)
        {
            ConnectionManager.RecordLaunchAttempt(tile.Profile);
            SaveConfigSafe();
            RebuildView();
            ShowStatus(result.Message, StatusSeverity.Info);

            if (_config.Preferences.MinimizeAfterLaunch)
            {
                MinimizeRequested?.Invoke();
            }
        }
        else
        {
            var detail = string.IsNullOrWhiteSpace(result.ErrorDetail)
                ? result.Message
                : $"{result.Message} {result.ErrorDetail}";
            ShowStatus(detail, StatusSeverity.Error);
        }

        return result;
    }

    public OperationResult AddManualConnection(
        string rawEndpoint,
        int? explicitPort,
        string? friendlyName,
        string? usernameHint,
        string? description,
        string? groupId,
        bool isFavorite,
        string? iconKey,
        RdpConnectionOptions? options)
    {
        var res = ConnectionManager.AddManualConnection(
            _config,
            rawEndpoint,
            explicitPort,
            friendlyName,
            usernameHint,
            description,
            groupId,
            isFavorite,
            iconKey,
            options,
            out var created);

        if (res.Success && created is not null)
        {
            SaveConfigSafe();
            RebuildView();
            ShowStatus($"Added connection '{created.DisplayTitle}'.", StatusSeverity.Info);
        }

        return res;
    }

    public OperationResult UpdateConnection(
        string connectionId,
        string? rawEndpoint,
        int? explicitPort,
        string? friendlyName,
        string? usernameHint,
        string? description,
        string? groupId,
        bool isFavorite,
        string? iconKey,
        RdpConnectionOptions? options)
    {
        var res = ConnectionManager.UpdateConnection(
            _config,
            connectionId,
            rawEndpoint,
            explicitPort,
            friendlyName,
            usernameHint,
            description,
            groupId,
            isFavorite,
            iconKey,
            options);

        if (res.Success)
        {
            SaveConfigSafe();
            RebuildView();
            ShowStatus("Saved connection changes.", StatusSeverity.Info);
        }

        return res;
    }

    public void ToggleFavorite(string connectionId)
    {
        var conn = _config.Connections.FirstOrDefault(c => string.Equals(c.Id, connectionId, StringComparison.Ordinal));
        if (conn is null) return;

        conn.IsFavorite = !conn.IsFavorite;
        SaveConfigSafe();
        RebuildView();
    }

    public void MoveConnectionToGroup(string connectionId, string? groupId)
    {
        var conn = _config.Connections.FirstOrDefault(c => string.Equals(c.Id, connectionId, StringComparison.Ordinal));
        if (conn is null) return;

        conn.GroupId = string.IsNullOrWhiteSpace(groupId) ? null : groupId;
        SaveConfigSafe();
        RebuildView();
    }

    public void MoveConnectionOrder(string connectionId, int delta, string? scopeGroupId)
    {
        if (_config.Preferences.SortBy != ConnectionSortBy.CustomOrder)
        {
            _config.Preferences.SortBy = ConnectionSortBy.CustomOrder;
            OnPropertyChanged(nameof(SortBy));
        }

        if (ConnectionManager.MoveConnectionOrder(_config, connectionId, delta, scopeGroupId))
        {
            SaveConfigSafe();
            RebuildView();
        }
    }

    public void DuplicateConnection(string connectionId)
    {
        var dup = ConnectionManager.DuplicateConnection(_config, connectionId);
        if (dup is null) return;

        SaveConfigSafe();
        RebuildView();
        ShowStatus($"Created duplicate profile '{dup.DisplayTitle}'.", StatusSeverity.Info);
    }

    public void HideConnection(string connectionId)
    {
        var conn = _config.Connections.FirstOrDefault(c => string.Equals(c.Id, connectionId, StringComparison.Ordinal));
        if (conn is null) return;

        var title = conn.DisplayTitle;
        if (!ConnectionManager.HideConnection(_config, connectionId))
        {
            return;
        }

        SaveConfigSafe();
        RebuildView();
        ShowStatus($"Hidden '{title}' from RDPDeck. Windows RDC history was not modified.", StatusSeverity.Info);
    }

    public void DeleteConnectionFromRdpDeck(string connectionId)
    {
        var conn = _config.Connections.FirstOrDefault(c => string.Equals(c.Id, connectionId, StringComparison.Ordinal));
        if (conn is null) return;

        var title = conn.DisplayTitle;
        var wasDiscovered = conn.Source == ConnectionSource.Discovered;
        if (!ConnectionManager.DeleteFromRdpDeck(_config, connectionId))
        {
            return;
        }

        SaveConfigSafe();
        RebuildView();

        ShowStatus(
            wasDiscovered
                ? $"Deleted '{title}' from RDPDeck and excluded it from automatic discovery. Windows RDC history was not modified."
                : $"Deleted '{title}' from RDPDeck. Windows RDC history was not modified.",
            StatusSeverity.Info);
    }

    public IReadOnlyList<RdcMruRegistryValue> FindMatchingWindowsMruEntries(ConnectionProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return _historyManager is null
            ? []
            : _historyManager.FindMatchingEntries(profile.OriginalEndpoint, profile.Port);
    }

    public bool IsMstscCurrentlyRunning() => _processInspector?.IsMstscRunning() ?? false;

    public RdcHistoryDeleteResult RemoveFromWindowsRdcHistory(string connectionId)
    {
        var conn = _config.Connections.FirstOrDefault(c => string.Equals(c.Id, connectionId, StringComparison.Ordinal));
        if (conn is null)
        {
            return new RdcHistoryDeleteResult(
                RdcHistoryDeleteOutcome.Failed,
                [],
                [],
                null,
                false,
                "Selected connection was not found.");
        }

        if (_historyManager is null)
        {
            return new RdcHistoryDeleteResult(
                RdcHistoryDeleteOutcome.Failed,
                [],
                [],
                null,
                false,
                "Windows RDC history management is not available in this session.");
        }

        var title = conn.DisplayTitle;
        var deleteResult = _historyManager.DeleteMatchingEntries(conn.OriginalEndpoint, conn.Port, title);

        if (deleteResult.Outcome is RdcHistoryDeleteOutcome.Succeeded or RdcHistoryDeleteOutcome.NothingToDelete)
        {
            // Remove ONLY the selected profile and persist local discovery exclusion so the
            // untouched Servers branch does not resurrect it on refresh, while leaving any
            // other manually configured profiles for the same endpoint intact.
            ConnectionManager.DeleteFromRdpDeck(_config, connectionId, forceDiscoveryExclusion: true);
            SaveConfigSafe();
            RebuildView();

            var status = deleteResult.Outcome == RdcHistoryDeleteOutcome.Succeeded
                ? $"Removed '{title}' from Windows RDC history and RDPDeck ({deleteResult.DeletedEntries.Count} MRU entry(ies) backed up and removed)."
                : $"No matching Windows RDC MRU entries remained; removed '{title}' from RDPDeck.";
            ShowStatus(status, StatusSeverity.Info);
        }
        else
        {
            var detail = string.IsNullOrWhiteSpace(deleteResult.ErrorDetail)
                ? deleteResult.Message
                : $"{deleteResult.Message} {deleteResult.ErrorDetail}";
            ShowStatus(detail, deleteResult.Outcome == RdcHistoryDeleteOutcome.PartialFailure
                ? StatusSeverity.Warning
                : StatusSeverity.Error);
        }

        return deleteResult;
    }

    public IReadOnlyList<RdcHistoryBackupInfo> ListRdcHistoryBackups() =>
        _backupStore?.ListBackups() ?? [];

    public RdcHistoryRestoreResult RestoreRdcHistoryBackup(RdcHistoryBackupDocument backup)
    {
        ArgumentNullException.ThrowIfNull(backup);

        if (_historyManager is null)
        {
            return new RdcHistoryRestoreResult(
                0,
                0,
                [],
                ["Windows RDC history manager is unavailable."],
                "Could not restore Windows RDC history.");
        }

        var result = _historyManager.RestoreBackup(backup);
        ShowStatus(
            result.SummaryMessage,
            result.HasErrors
                ? StatusSeverity.Error
                : (result.HasConflicts ? StatusSeverity.Warning : StatusSeverity.Info));
        return result;
    }

    public void RestoreDeletedExclusion(string normalizedKey)
    {
        if (!ConnectionManager.RestoreDeletedExclusion(_config, normalizedKey, out _))
        {
            return;
        }

        // Re-enrich from current registry if still present (e.g., UsernameHint in Servers)
        RunDiscovery(showIfUnchanged: false);
        SaveConfigSafe();
        RebuildView();
        ShowStatus("Restored deleted connection in RDPDeck.", StatusSeverity.Info);
    }

    public void RestoreAllDeletedExclusions()
    {
        var count = ConnectionManager.RestoreAllDeletedExclusions(_config);
        if (count == 0)
        {
            return;
        }

        RunDiscovery(showIfUnchanged: false);
        SaveConfigSafe();
        RebuildView();
        ShowStatus($"Restored {count} deleted connection(s) in RDPDeck.", StatusSeverity.Info);
    }

    public void HideOrDeleteConnection(string connectionId)
    {
        var conn = _config.Connections.FirstOrDefault(c => string.Equals(c.Id, connectionId, StringComparison.Ordinal));
        if (conn is null) return;

        if (conn.Source == ConnectionSource.Discovered)
        {
            HideConnection(connectionId);
        }
        else
        {
            DeleteConnectionFromRdpDeck(connectionId);
        }
    }

    public void RestoreHiddenConnection(string connectionId)
    {
        if (!ConnectionManager.RestoreHiddenConnection(_config, connectionId))
        {
            return;
        }

        SaveConfigSafe();
        RebuildView();
        ShowStatus("Restored hidden connection.", StatusSeverity.Info);
    }

    public void RestoreAllHiddenConnections()
    {
        var hiddenIds = _config.Connections.Where(c => c.IsHidden).Select(c => c.Id).ToList();
        foreach (var id in hiddenIds)
        {
            ConnectionManager.RestoreHiddenConnection(_config, id);
        }

        _config.HiddenDiscoveredKeys.Clear();
        SaveConfigSafe();
        RebuildView();
        ShowStatus("Restored all hidden connections.", StatusSeverity.Info);
    }

    public OperationResult CreateGroup(string name)
    {
        var res = ConnectionManager.CreateGroup(_config, name, out _);
        if (res.Success)
        {
            SaveConfigSafe();
            RebuildView();
        }
        return res;
    }

    public OperationResult RenameGroup(string groupId, string newName)
    {
        var res = ConnectionManager.RenameGroup(_config, groupId, newName);
        if (res.Success)
        {
            SaveConfigSafe();
            RebuildView();
        }
        return res;
    }

    public void ReorderGroup(string groupId, int delta)
    {
        if (ConnectionManager.ReorderGroup(_config, groupId, delta))
        {
            SaveConfigSafe();
            RebuildView();
        }
    }

    public void DeleteGroup(string groupId)
    {
        if (ConnectionManager.DeleteGroup(_config, groupId))
        {
            SaveConfigSafe();
            RebuildView();
        }
    }

    public OperationResult AddCustomIconFromFile(string filePath, out CustomIconAsset? asset)
    {
        asset = null;
        try
        {
            var info = new FileInfo(filePath);
            if (!info.Exists)
            {
                return OperationResult.Fail("Selected image file does not exist.");
            }

            if (info.Length > Core.Validation.EndpointParser.MaxCustomIconBytes)
            {
                return OperationResult.Fail($"Icon file exceeds maximum size ({Core.Validation.EndpointParser.MaxCustomIconBytes / 1024} KB).");
            }

            var bytes = File.ReadAllBytes(filePath);
            var res = ConnectionManager.AddCustomIcon(_config, Path.GetFileNameWithoutExtension(filePath), bytes, out asset);
            if (res.Success)
            {
                SaveConfigSafe();
            }
            return res;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return OperationResult.Fail($"Could not read icon file: {ex.Message}");
        }
    }

    public RdpImportResult ParseRdpFileForImport(string filePath) => _rdpFileParser.ParseFile(filePath);

    public void CommitImportedRdpProfile(ConnectionProfile profile, string? groupId, bool isFavorite)
    {
        ArgumentNullException.ThrowIfNull(profile);

        var nextOrder = _config.Connections.Count == 0 ? 0 : _config.Connections.Max(c => c.SortOrder) + 1;
        profile.GroupId = string.IsNullOrWhiteSpace(groupId) ? null : groupId;
        profile.IsFavorite = isFavorite;
        profile.SortOrder = nextOrder;

        _config.Connections.Add(profile);
        SaveConfigSafe();
        RebuildView();
        ShowStatus($"Imported '{profile.DisplayTitle}' from .rdp file.", StatusSeverity.Info);
    }

    public OperationResult ExportConfigurationToFile(string filePath)
    {
        try
        {
            var json = _portabilityService.ExportToJson(_config);
            File.WriteAllText(filePath, json, System.Text.Encoding.UTF8);
            ShowStatus($"Exported portable configuration to '{Path.GetFileName(filePath)}'.", StatusSeverity.Info);
            return OperationResult.Ok;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowStatus($"Failed to export configuration: {ex.Message}", StatusSeverity.Error);
            return OperationResult.Fail(ex.Message);
        }
    }

    public ConfigImportValidationResult ValidateConfigurationImportFile(string filePath)
    {
        try
        {
            var info = new FileInfo(filePath);
            if (!info.Exists)
            {
                return ConfigImportValidationResult.Failure("Selected configuration file does not exist.");
            }

            if (info.Length > ConfigPortabilityService.MaxImportJsonBytes)
            {
                return ConfigImportValidationResult.Failure("Selected configuration file exceeds maximum size (5 MB).");
            }

            var json = File.ReadAllText(filePath, System.Text.Encoding.UTF8);
            return _portabilityService.ParseAndValidateImport(json);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ConfigImportValidationResult.Failure($"Could not read configuration file: {ex.Message}");
        }
    }

    public ConfigMergeSummary ApplyConfigurationMerge(RdpDeckConfig validatedImport)
    {
        var summary = _portabilityService.MergeInto(_config, validatedImport);
        SaveConfigSafe();
        RebuildView();
        ShowStatus(
            $"Merged configuration ({summary.ConnectionsAdded} added, {summary.ConnectionsUpdated} updated, {summary.GroupsAdded} groups added).",
            StatusSeverity.Info);
        return summary;
    }

    public void ApplyConfigurationReplace(RdpDeckConfig validatedImport)
    {
        _config = _portabilityService.PrepareReplacement(validatedImport);
        SaveConfigSafe();
        _applyTheme?.Invoke(_config.Preferences.Theme);
        NotifyViewPreferenceChanged();
        RebuildView();
        ShowStatus($"Replaced configuration ({_config.Connections.Count} connections loaded).", StatusSeverity.Info);
    }

    public void RestoreDefaultSettings()
    {
        _portabilityService.RestoreDefaultPreferences(_config);
        if (_startupManager is not null)
        {
            _startupManager.SetEnabled(false);
        }

        SaveConfigSafe();
        _applyTheme?.Invoke(_config.Preferences.Theme);
        NotifyViewPreferenceChanged();
        RebuildView();
        ShowStatus("Restored default application settings.", StatusSeverity.Info);
    }

    public OperationResult UpdatePreferences(AppPreferences updated)
    {
        ArgumentNullException.ThrowIfNull(updated);

        var previousLaunchAtSignIn = _config.Preferences.LaunchAtSignIn;
        if (updated.LaunchAtSignIn != previousLaunchAtSignIn && _startupManager is not null)
        {
            var (ok, err) = _startupManager.SetEnabled(updated.LaunchAtSignIn);
            if (!ok)
            {
                return OperationResult.Fail(err ?? "Could not update Windows startup registration.");
            }
        }

        _config.Preferences = updated.Clone();
        SaveConfigSafe();
        _applyTheme?.Invoke(_config.Preferences.Theme);
        NotifyViewPreferenceChanged();
        RebuildView();
        ShowStatus("Settings saved.", StatusSeverity.Info);
        return OperationResult.Ok;
    }

    public void SaveWindowBounds(double left, double top, double width, double height, bool maximized)
    {
        if (!_config.Preferences.RememberWindowBounds)
        {
            return;
        }

        _config.Preferences.WindowLeft = left;
        _config.Preferences.WindowTop = top;
        _config.Preferences.WindowWidth = width;
        _config.Preferences.WindowHeight = height;
        _config.Preferences.WindowMaximized = maximized;
        SaveConfigSafe();
    }

    public void NotifyEndpointCopied(string endpoint)
    {
        ShowStatus($"Copied '{endpoint}' to clipboard.", StatusSeverity.Info);
    }

    public void ShowStatus(string message, StatusSeverity severity)
    {
        StatusMessage = message;
        StatusSeverity = severity;
        IsStatusVisible = !string.IsNullOrWhiteSpace(message);
    }

    private DiscoveryMergeResult RunDiscovery(bool showIfUnchanged)
    {
        var snapshot = _registryReader.ReadCurrentUserHistory();
        var merge = _discoveryService.MergeIntoConfig(_config, snapshot);
        if (merge.AddedCount > 0 || merge.UpdatedCount > 0 || showIfUnchanged)
        {
            SaveConfigSafe();
        }

        return merge;
    }

    private void RebuildView()
    {
        Groups.Clear();
        foreach (var group in _config.Groups.OrderBy(g => g.SortOrder).ThenBy(g => g.Name, StringComparer.OrdinalIgnoreCase))
        {
            Groups.Add(group);
        }

        HiddenConnections.Clear();
        foreach (var hidden in _config.Connections.Where(c => c.IsHidden).OrderBy(c => c.DisplayTitle, StringComparer.OrdinalIgnoreCase))
        {
            HiddenConnections.Add(hidden);
        }

        DeletedExclusions.Clear();
        foreach (var excluded in _config.DeletedDiscoveredExclusions.OrderByDescending(e => e.DeletedAtUtc))
        {
            DeletedExclusions.Add(excluded);
        }

        var groupNames = _config.Groups.ToDictionary(g => g.Id, g => g.Name, StringComparer.Ordinal);
        var builtSections = ConnectionQueryService.BuildSections(_config, _searchQuery, _config.Preferences.SortBy);

        Sections.Clear();
        foreach (var section in builtSections)
        {
            var tileVms = section.Connections.Select(c =>
            {
                var gName = !string.IsNullOrWhiteSpace(c.GroupId) && groupNames.TryGetValue(c.GroupId, out var name)
                    ? name
                    : null;
                return new ConnectionTileViewModel(c, gName, _config.CustomIcons);
            });

            Sections.Add(new ConnectionSectionViewModel(
                section.SectionId,
                section.Title,
                section.GroupId,
                section.IsFavoritesSection,
                section.IsRecentSection,
                section.IsUngroupedSection,
                section.IsCollapsed,
                tileVms,
                OnSectionCollapseToggled));
        }

        OnPropertyChanged(nameof(HasHiddenConnections));
        OnPropertyChanged(nameof(HiddenCount));
        OnPropertyChanged(nameof(HasDeletedExclusions));
        OnPropertyChanged(nameof(DeletedExclusionCount));
        OnPropertyChanged(nameof(HasHiddenOrExcludedConnections));
        OnPropertyChanged(nameof(HiddenAndExcludedCount));
        OnPropertyChanged(nameof(VisibleConnectionCount));
        OnPropertyChanged(nameof(HasNoConnections));
        OnPropertyChanged(nameof(HasNoSearchMatches));
        OnPropertyChanged(nameof(ConnectionCountSummary));
    }

    private void OnSectionCollapseToggled(ConnectionSectionViewModel section)
    {
        if (string.IsNullOrEmpty(section.GroupId))
        {
            return;
        }

        var grp = _config.Groups.FirstOrDefault(g => string.Equals(g.Id, section.GroupId, StringComparison.Ordinal));
        if (grp is not null)
        {
            grp.IsCollapsed = section.IsCollapsed;
            SaveConfigSafe();
        }
    }

    private void NotifyViewPreferenceChanged()
    {
        OnPropertyChanged(nameof(ViewMode));
        OnPropertyChanged(nameof(IsGridView));
        OnPropertyChanged(nameof(IsListView));
        OnPropertyChanged(nameof(SortBy));
        OnPropertyChanged(nameof(TileWidth));
        OnPropertyChanged(nameof(TileMinHeight));
    }

    private void SaveConfigSafe()
    {
        try
        {
            _configStore.Save(_config);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowStatus($"Could not save configuration: {ex.Message}", StatusSeverity.Error);
        }
    }
}
