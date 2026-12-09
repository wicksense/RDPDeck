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
using RDPDeck.Core.Validation;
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
    private bool _hasPendingConfigSave;
    private LegacyPendingJournalNotice? _legacyPendingJournal;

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
        RetrySaveCommand = new RelayCommand(() => RetrySaveConfig());
        SetGridViewCommand = new RelayCommand(() => ViewMode = ViewMode.Grid);
        SetListViewCommand = new RelayCommand(() => ViewMode = ViewMode.List);
    }

    public event Action? MinimizeRequested;

    /// <summary>
    /// Optional interactive confirmation hook invoked before launching a directly associated .rdp file
    /// whose content changed since association, whose internal target address differs from the profile,
    /// or which contains security/redirection directives applied directly by native mstsc.exe (RDP-008).
    /// </summary>
    public Func<ConnectionProfile, AssociatedRdpFileInspection, bool>? ConfirmDirectAssociatedLaunch { get; set; }

    public RdpDeckConfig Config => _config;
    public string ConfigDirectory => _configStore.ConfigDirectory;
    public string RdcHistoryBackupDirectory => _backupStore?.BackupDirectory ?? RdcHistoryBackupStore.GetDefaultBackupDirectory();
    public LegacyPendingJournalNotice? LegacyPendingJournal => _legacyPendingJournal;
    public bool HasLegacyPendingJournal => _legacyPendingJournal?.Exists == true;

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
    public ICommand RetrySaveCommand { get; }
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

    public bool HasPendingConfigSave
    {
        get => _hasPendingConfigSave;
        private set => SetProperty(ref _hasPendingConfigSave, value);
    }

    public ViewMode ViewMode
    {
        get => _config.Preferences.ViewMode;
        set
        {
            if (_config.Preferences.ViewMode != value)
            {
                _config.Preferences.ViewMode = value;
                _ = SaveConfigSafe();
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
                _ = SaveConfigSafe();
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

        // Preserve any legacy pending-exclusions.json from earlier development builds untouched;
        // never auto-replay stale records or delete profiles automatically.
        _legacyPendingJournal = LegacyPendingExclusionInspector.Inspect(_configStore.ConfigDirectory);
        OnPropertyChanged(nameof(LegacyPendingJournal));
        OnPropertyChanged(nameof(HasLegacyPendingJournal));

        var hasStartupWarning = false;
        if (loadResult.WasCorrupted && !string.IsNullOrWhiteSpace(loadResult.WarningMessage))
        {
            var warning = _legacyPendingJournal.Exists && !string.IsNullOrWhiteSpace(_legacyPendingJournal.WarningMessage)
                ? $"{loadResult.WarningMessage} {_legacyPendingJournal.WarningMessage}"
                : loadResult.WarningMessage;
            ShowStatus(warning, StatusSeverity.Warning);
            hasStartupWarning = true;
        }
        else if (_legacyPendingJournal.Exists && !string.IsNullOrWhiteSpace(_legacyPendingJournal.WarningMessage))
        {
            ShowStatus(_legacyPendingJournal.WarningMessage, StatusSeverity.Warning);
            hasStartupWarning = true;
        }

        if (_config.Preferences.AutoDiscoverRdcHistory)
        {
            var (merge, saveResult) = RunDiscovery(showIfUnchanged: false);
            if (!saveResult.Success)
            {
                // Preserve save error banner (RDP-005)
            }
            else if (!hasStartupWarning && loadResult.WasMissing && merge.AddedCount > 0)
            {
                var noun = merge.AddedCount == 1 ? "connection" : "connections";
                ShowStatus($"Discovered {merge.AddedCount} {noun} from Windows Remote Desktop history.", StatusSeverity.Info);
            }
        }

        NotifyViewPreferenceChanged();
        RebuildView();
    }

    public OperationResult RetrySaveConfig()
    {
        var saveResult = SaveConfigSafe();
        if (saveResult.Success)
        {
            ShowStatus("Configuration saved successfully.", StatusSeverity.Info);
        }

        return saveResult;
    }

    public void RefreshHistory()
    {
        var (merge, saveResult) = RunDiscovery(showIfUnchanged: true);
        RebuildView();

        if (!saveResult.Success)
        {
            // Never overwrite save failure with a success message (RDP-005)
            return;
        }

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

        // RDP-008 / FU-004: Inspect directly associated .rdp files before launching.
        // Refuse launch whenever the file is missing, unreadable/oversized, or cannot be compared
        // against its stored digest. Note: pre-launch inspection cannot eliminate subsequent OS-level
        // file replacement races before mstsc.exe opens the path.
        if (tile.Profile.RdpOptions.HasAssociatedRdpFile)
        {
            var associatedPath = tile.Profile.RdpOptions.AssociatedRdpFilePath!.Trim();
            var inspection = _rdpFileParser.InspectAssociatedFile(associatedPath);
            if (!inspection.Exists)
            {
                var missing = new LaunchResult(
                    Launched: false,
                    Message: "The associated .rdp configuration file could not be found.",
                    ErrorDetail: "Update or clear the associated .rdp file path in the connection settings.");
                ShowStatus($"{missing.Message} {missing.ErrorDetail}", StatusSeverity.Error);
                return missing;
            }

            if (!inspection.IsReadable)
            {
                var uninspectable = new LaunchResult(
                    Launched: false,
                    Message: "Refused to launch the associated .rdp file because it could not be inspected.",
                    ErrorDetail: inspection.ErrorMessage ?? "The file could not be read or exceeds the 256 KB inspection limit.");
                ShowStatus($"{uninspectable.Message} {uninspectable.ErrorDetail}", StatusSeverity.Error);
                return uninspectable;
            }

            if (!string.IsNullOrWhiteSpace(tile.Profile.RdpOptions.AssociatedRdpFileSha256)
                && string.IsNullOrWhiteSpace(inspection.ContentSha256Hex))
            {
                var unverifiable = new LaunchResult(
                    Launched: false,
                    Message: "Refused to launch the associated .rdp file because its digest could not be verified against the stored digest.",
                    ErrorDetail: "Inspect the file manually and re-associate it in connection settings if trusted.");
                ShowStatus($"{unverifiable.Message} {unverifiable.ErrorDetail}", StatusSeverity.Error);
                return unverifiable;
            }

            var profileParsed = EndpointParser.TryParse(tile.Profile.OriginalEndpoint, tile.Profile.Port);
            var profileKey = profileParsed.IsValid ? profileParsed.Endpoint?.NormalizedKey : null;
            var hashChanged = !string.IsNullOrWhiteSpace(tile.Profile.RdpOptions.AssociatedRdpFileSha256)
                && !string.IsNullOrWhiteSpace(inspection.ContentSha256Hex)
                && !string.Equals(tile.Profile.RdpOptions.AssociatedRdpFileSha256, inspection.ContentSha256Hex, StringComparison.OrdinalIgnoreCase);
            var targetDiffers = !string.IsNullOrWhiteSpace(profileKey)
                && !string.IsNullOrWhiteSpace(inspection.NormalizedEndpointKey)
                && !string.Equals(profileKey, inspection.NormalizedEndpointKey, StringComparison.Ordinal);
            var hasDirectives = inspection.SecurityOrRedirectionDirectives.Count > 0;
            var destinationUnknown = string.IsNullOrWhiteSpace(inspection.EffectiveAddress);

            if (hashChanged || targetDiffers || hasDirectives || destinationUnknown)
            {
                if (ConfirmDirectAssociatedLaunch is null)
                {
                    var refused = new LaunchResult(
                        Launched: false,
                        Message: "Refused to launch the associated .rdp file without explicit user confirmation.",
                        ErrorDetail: "The file changed since association, points to a different or unparsed destination, or contains security/redirection directives.");
                    ShowStatus($"{refused.Message} {refused.ErrorDetail}", StatusSeverity.Error);
                    return refused;
                }

                if (!ConfirmDirectAssociatedLaunch(tile.Profile, inspection))
                {
                    var cancelled = new LaunchResult(false, "Launch cancelled by user.");
                    ShowStatus(cancelled.Message, StatusSeverity.Info);
                    return cancelled;
                }

                if (hashChanged && !string.IsNullOrWhiteSpace(inspection.ContentSha256Hex))
                {
                    tile.Profile.RdpOptions.AssociatedRdpFileSha256 = inspection.ContentSha256Hex;
                }
            }
        }

        var result = _launcher.Launch(tile.Profile);
        if (result.Launched)
        {
            ConnectionManager.RecordLaunchAttempt(tile.Profile);
            var saveResult = SaveConfigSafe();
            RebuildView();

            if (saveResult.Success)
            {
                ShowStatus(result.Message, StatusSeverity.Info);
            }
            else
            {
                ShowStatus(
                    $"{result.Message} However, local launch history could not be saved: {saveResult.ErrorMessage}",
                    StatusSeverity.Warning);
            }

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
        // FU-003: Validate candidate configuration (collection caps + serialized byte size) before committing
        var candidate = _config.Clone();
        var res = ConnectionManager.AddManualConnection(
            candidate,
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

        if (!res.Success || created is null)
        {
            return res;
        }

        var (saveValid, _, validationError) = ConfigStore.ValidateAndSerializeForSave(candidate);
        if (!saveValid)
        {
            var err = validationError ?? "Adding this connection would exceed configuration limits.";
            ShowStatus(err, StatusSeverity.Error);
            return OperationResult.Fail(err);
        }

        _config = candidate;
        var saveResult = SaveConfigSafe();
        RebuildView();
        if (!saveResult.Success)
        {
            return OperationResult.Fail($"Added connection in memory, but could not save configuration: {saveResult.ErrorMessage}");
        }

        ShowStatus($"Added connection '{created.DisplayTitle}'.", StatusSeverity.Info);
        return OperationResult.Ok;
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
        var candidate = _config.Clone();
        var res = ConnectionManager.UpdateConnection(
            candidate,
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

        if (!res.Success)
        {
            return res;
        }

        var (saveValid, _, validationError) = ConfigStore.ValidateAndSerializeForSave(candidate);
        if (!saveValid)
        {
            var err = validationError ?? "Updated connection exceeds configuration limits.";
            ShowStatus(err, StatusSeverity.Error);
            return OperationResult.Fail(err);
        }

        _config = candidate;
        var saveResult = SaveConfigSafe();
        RebuildView();
        if (!saveResult.Success)
        {
            return OperationResult.Fail($"Updated connection in memory, but could not save configuration: {saveResult.ErrorMessage}");
        }

        ShowStatus("Saved connection changes.", StatusSeverity.Info);
        return OperationResult.Ok;
    }

    public void ToggleFavorite(string connectionId)
    {
        var conn = ConnectionManager.FindUniqueConnectionById(_config, connectionId, out var err);
        if (conn is null)
        {
            if (!string.IsNullOrWhiteSpace(err)) ShowStatus(err, StatusSeverity.Error);
            return;
        }

        conn.IsFavorite = !conn.IsFavorite;
        _ = SaveConfigSafe();
        RebuildView();
    }

    public void MoveConnectionToGroup(string connectionId, string? groupId)
    {
        var conn = ConnectionManager.FindUniqueConnectionById(_config, connectionId, out var err);
        if (conn is null)
        {
            if (!string.IsNullOrWhiteSpace(err)) ShowStatus(err, StatusSeverity.Error);
            return;
        }

        conn.GroupId = string.IsNullOrWhiteSpace(groupId) ? null : groupId;
        _ = SaveConfigSafe();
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
            _ = SaveConfigSafe();
            RebuildView();
        }
    }

    public void DuplicateConnection(string connectionId)
    {
        var candidate = _config.Clone();
        var dup = ConnectionManager.DuplicateConnection(candidate, connectionId);
        if (dup is null)
        {
            if (_config.Connections.Count >= ConfigValidator.MaxConnections)
            {
                ShowStatus($"Cannot duplicate connection: maximum limit of {ConfigValidator.MaxConnections} connections reached.", StatusSeverity.Error);
            }
            return;
        }

        var (saveValid, _, validationError) = ConfigStore.ValidateAndSerializeForSave(candidate);
        if (!saveValid)
        {
            ShowStatus(validationError ?? "Duplicating this connection would exceed configuration limits.", StatusSeverity.Error);
            return;
        }

        _config = candidate;
        var saveResult = SaveConfigSafe();
        RebuildView();
        if (saveResult.Success)
        {
            ShowStatus($"Created duplicate profile '{dup.DisplayTitle}'.", StatusSeverity.Info);
        }
    }

    public OperationResult HideConnection(string connectionId)
    {
        var conn = ConnectionManager.FindUniqueConnectionById(_config, connectionId, out var err);
        if (conn is null)
        {
            return OperationResult.Fail(err ?? "Connection not found.");
        }

        return HideConnection(conn);
    }

    public OperationResult HideConnection(ConnectionProfile targetProfile)
    {
        ArgumentNullException.ThrowIfNull(targetProfile);

        var title = targetProfile.DisplayTitle;
        if (!ConnectionManager.HideConnection(_config, targetProfile))
        {
            return OperationResult.Fail("Connection not found.");
        }

        var saveResult = SaveConfigSafe();
        RebuildView();
        if (!saveResult.Success)
        {
            ShowStatus(
                $"Hidden '{title}' in this session, but could not save configuration: {saveResult.ErrorMessage}",
                StatusSeverity.Error);
            return saveResult;
        }

        ShowStatus($"Hidden '{title}' from RDPDeck. Windows RDC history was not modified.", StatusSeverity.Info);
        return OperationResult.Ok;
    }

    public OperationResult DeleteConnectionFromRdpDeck(string connectionId)
    {
        var conn = ConnectionManager.FindUniqueConnectionById(_config, connectionId, out var err);
        if (conn is null)
        {
            ShowStatus(err ?? "Connection not found.", StatusSeverity.Error);
            return OperationResult.Fail(err ?? "Connection not found.");
        }

        return DeleteConnectionFromRdpDeck(conn);
    }

    public OperationResult DeleteConnectionFromRdpDeck(ConnectionProfile targetProfile)
    {
        ArgumentNullException.ThrowIfNull(targetProfile);

        var title = targetProfile.DisplayTitle;
        var wasDiscovered = targetProfile.Source == ConnectionSource.Discovered;
        if (!ConnectionManager.DeleteFromRdpDeck(_config, targetProfile))
        {
            return OperationResult.Fail("Connection not found.");
        }

        var saveResult = SaveConfigSafe();
        RebuildView();

        if (!saveResult.Success)
        {
            ShowStatus(
                $"Removed '{title}' from the current session, but could not save configuration: {saveResult.ErrorMessage}",
                StatusSeverity.Error);
            return saveResult;
        }

        ShowStatus(
            wasDiscovered
                ? $"Deleted '{title}' from RDPDeck and excluded it from automatic discovery. Windows RDC history was not modified."
                : $"Deleted '{title}' from RDPDeck. Windows RDC history was not modified.",
            StatusSeverity.Info);
        return OperationResult.Ok;
    }

    public IReadOnlyList<RdcMruRegistryValue> FindMatchingWindowsMruEntries(ConnectionProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return _historyManager is null
            ? []
            : _historyManager.FindMatchingEntries(profile.OriginalEndpoint, profile.Port);
    }

    public bool IsMstscCurrentlyRunning() => _processInspector?.IsMstscRunning() ?? false;

    /// <summary>
    /// Creates an immutable confirmation target bound directly to the exact selected profile
    /// and its single authoritative effective endpoint (RDP-001, RDP-002).
    /// </summary>
    public (bool IsValid, ConfirmedHistoryRemovalTarget? Target, string? ErrorMessage) CreateConfirmedHistoryRemovalTarget(
        ConnectionProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);

        if (!_config.Connections.Any(c => ReferenceEquals(c, profile)))
        {
            return (false, null, "Selected connection is no longer present in configuration.");
        }

        var idCount = _config.Connections.Count(c => string.Equals(c.Id, profile.Id, StringComparison.Ordinal));
        if (idCount != 1)
        {
            return (false, null, $"Ambiguous duplicate connection ID '{profile.Id}'. Removal refused.");
        }

        var parsed = EndpointParser.TryParse(profile.OriginalEndpoint, profile.Port);
        if (!parsed.IsValid || parsed.Endpoint is null)
        {
            return (false, null, $"Invalid or contradictory connection endpoint: {parsed.ErrorMessage}");
        }

        var target = new ConfirmedHistoryRemovalTarget(
            Profile: profile,
            ProfileId: profile.Id,
            FriendlyName: profile.DisplayTitle,
            EffectiveEndpoint: parsed.Endpoint.EffectiveEndpoint,
            NormalizedKey: parsed.Endpoint.NormalizedKey);

        return (true, target, null);
    }

    public RdcHistoryDeleteResult RemoveFromWindowsRdcHistory(string connectionId)
    {
        var conn = ConnectionManager.FindUniqueConnectionById(_config, connectionId, out var lookupError);
        if (conn is null)
        {
            var err = lookupError ?? "Selected connection was not found.";
            ShowStatus(err, StatusSeverity.Error);
            return new RdcHistoryDeleteResult(
                RdcHistoryDeleteOutcome.Failed,
                [],
                [],
                null,
                false,
                err);
        }

        var (valid, target, targetError) = CreateConfirmedHistoryRemovalTarget(conn);
        if (!valid || target is null)
        {
            var err = targetError ?? "Selected connection target could not be validated.";
            ShowStatus(err, StatusSeverity.Error);
            return new RdcHistoryDeleteResult(
                RdcHistoryDeleteOutcome.Failed,
                [],
                [],
                null,
                false,
                err);
        }

        return RemoveFromWindowsRdcHistory(target);
    }

    public RdcHistoryDeleteResult RemoveFromWindowsRdcHistory(ConfirmedHistoryRemovalTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);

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

        // RDP-001/RDP-002: Verify exact profile reference, ID uniqueness, and unchanged effective endpoint
        var verified = CreateConfirmedHistoryRemovalTarget(target.Profile);
        if (!verified.IsValid
            || verified.Target is null
            || !string.Equals(verified.Target.ProfileId, target.ProfileId, StringComparison.Ordinal)
            || !string.Equals(verified.Target.NormalizedKey, target.NormalizedKey, StringComparison.Ordinal))
        {
            var msg = verified.ErrorMessage ?? "The selected connection changed or became ambiguous after confirmation. Removal aborted.";
            ShowStatus(msg, StatusSeverity.Error);
            return new RdcHistoryDeleteResult(
                RdcHistoryDeleteOutcome.Failed,
                [],
                [],
                null,
                false,
                msg);
        }

        // Windows RDC history removal is completely independent of RDPDeck local connection management:
        // it modifies ONLY matching Windows RDC MRU registry values (with verified local backup) and
        // never deletes, hides, or excludes RDPDeck connection profiles or saves local config.json.
        var deleteResult = _historyManager.DeleteMatchingEntries(
            target.EffectiveEndpoint,
            explicitPort: null,
            friendlyName: target.FriendlyName);

        if (deleteResult.Outcome == RdcHistoryDeleteOutcome.Succeeded)
        {
            ShowStatus(
                $"Removed {deleteResult.DeletedEntries.Count} Windows RDC MRU entry(ies) for '{target.FriendlyName}' ({target.EffectiveEndpoint}) (backup saved). Your RDPDeck tile was kept unchanged; use 'Delete from RDPDeck' separately to remove it.",
                StatusSeverity.Info);
            return deleteResult;
        }

        if (deleteResult.Outcome == RdcHistoryDeleteOutcome.NothingToDelete)
        {
            ShowStatus(
                $"No matching Windows RDC MRU entries remained for '{target.FriendlyName}' ({target.EffectiveEndpoint}). Your RDPDeck tile was kept unchanged.",
                StatusSeverity.Info);
            return deleteResult;
        }

        var detail = string.IsNullOrWhiteSpace(deleteResult.ErrorDetail)
            ? deleteResult.Message
            : $"{deleteResult.Message} {deleteResult.ErrorDetail}";
        ShowStatus(detail, deleteResult.Outcome is RdcHistoryDeleteOutcome.PartialFailure or RdcHistoryDeleteOutcome.RdcProcessRunning or RdcHistoryDeleteOutcome.ConcurrencyConflict
            ? StatusSeverity.Warning
            : StatusSeverity.Error);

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
        _ = RunDiscovery(showIfUnchanged: false);
        var saveResult = SaveConfigSafe();
        RebuildView();
        if (saveResult.Success)
        {
            ShowStatus("Restored deleted connection in RDPDeck.", StatusSeverity.Info);
        }
    }

    public void RestoreAllDeletedExclusions()
    {
        var count = ConnectionManager.RestoreAllDeletedExclusions(_config);
        if (count == 0)
        {
            return;
        }

        _ = RunDiscovery(showIfUnchanged: false);
        var saveResult = SaveConfigSafe();
        RebuildView();
        if (saveResult.Success)
        {
            ShowStatus($"Restored {count} deleted connection(s) in RDPDeck.", StatusSeverity.Info);
        }
    }

    public void HideOrDeleteConnection(string connectionId)
    {
        var conn = ConnectionManager.FindUniqueConnectionById(_config, connectionId, out var err);
        if (conn is null)
        {
            if (!string.IsNullOrWhiteSpace(err)) ShowStatus(err, StatusSeverity.Error);
            return;
        }

        if (conn.Source == ConnectionSource.Discovered)
        {
            _ = HideConnection(conn);
        }
        else
        {
            _ = DeleteConnectionFromRdpDeck(conn);
        }
    }

    public void RestoreHiddenConnection(string connectionId)
    {
        if (!ConnectionManager.RestoreHiddenConnection(_config, connectionId))
        {
            return;
        }

        var saveResult = SaveConfigSafe();
        RebuildView();
        if (saveResult.Success)
        {
            ShowStatus("Restored hidden connection.", StatusSeverity.Info);
        }
    }

    public void RestoreAllHiddenConnections()
    {
        var hiddenIds = _config.Connections.Where(c => c.IsHidden).Select(c => c.Id).ToList();
        foreach (var id in hiddenIds)
        {
            ConnectionManager.RestoreHiddenConnection(_config, id);
        }

        _config.HiddenDiscoveredKeys.Clear();
        var saveResult = SaveConfigSafe();
        RebuildView();
        if (saveResult.Success)
        {
            ShowStatus("Restored all hidden connections.", StatusSeverity.Info);
        }
    }

    public OperationResult CreateGroup(string name)
    {
        var candidate = _config.Clone();
        var res = ConnectionManager.CreateGroup(candidate, name, out _);
        if (!res.Success)
        {
            return res;
        }

        var (saveValid, _, validationError) = ConfigStore.ValidateAndSerializeForSave(candidate);
        if (!saveValid)
        {
            var err = validationError ?? "Creating this group would exceed configuration limits.";
            ShowStatus(err, StatusSeverity.Error);
            return OperationResult.Fail(err);
        }

        _config = candidate;
        var saveResult = SaveConfigSafe();
        RebuildView();
        if (!saveResult.Success)
        {
            return OperationResult.Fail($"Created group in memory, but could not save configuration: {saveResult.ErrorMessage}");
        }

        return OperationResult.Ok;
    }

    public OperationResult RenameGroup(string groupId, string newName)
    {
        var res = ConnectionManager.RenameGroup(_config, groupId, newName);
        if (res.Success)
        {
            var saveResult = SaveConfigSafe();
            RebuildView();
            if (!saveResult.Success)
            {
                return OperationResult.Fail($"Renamed group in memory, but could not save configuration: {saveResult.ErrorMessage}");
            }
        }
        return res;
    }

    public void ReorderGroup(string groupId, int delta)
    {
        if (ConnectionManager.ReorderGroup(_config, groupId, delta))
        {
            _ = SaveConfigSafe();
            RebuildView();
        }
    }

    public void DeleteGroup(string groupId)
    {
        if (ConnectionManager.DeleteGroup(_config, groupId))
        {
            _ = SaveConfigSafe();
            RebuildView();
        }
    }

    public OperationResult AddCustomIconFromFile(string filePath, out CustomIconAsset? asset)
    {
        asset = null;

        // H-001: Single-handle bounded read
        var read = BoundedFileReader.ReadAllBytes(filePath, EndpointParser.MaxCustomIconBytes);
        if (read.FileNotFound)
        {
            return OperationResult.Fail("Selected image file does not exist.");
        }

        if (read.ExceededLimit)
        {
            return OperationResult.Fail($"Icon file exceeds maximum size ({EndpointParser.MaxCustomIconBytes / 1024} KB).");
        }

        if (!read.Success || read.Bytes is null)
        {
            return OperationResult.Fail(read.ErrorMessage ?? "Could not read icon file.");
        }

        var candidate = _config.Clone();
        var res = ConnectionManager.AddCustomIcon(candidate, Path.GetFileNameWithoutExtension(filePath), read.Bytes, out asset);
        if (!res.Success)
        {
            return res;
        }

        var (saveValid, _, validationError) = ConfigStore.ValidateAndSerializeForSave(candidate);
        if (!saveValid)
        {
            asset = null;
            var err = validationError ?? "Adding this custom icon would exceed configuration limits.";
            ShowStatus(err, StatusSeverity.Error);
            return OperationResult.Fail(err);
        }

        _config = candidate;
        var saveResult = SaveConfigSafe();
        if (!saveResult.Success)
        {
            return OperationResult.Fail($"Added icon in memory, but could not save configuration: {saveResult.ErrorMessage}");
        }

        return OperationResult.Ok;
    }

    public RdpImportResult ParseRdpFileForImport(string filePath) => _rdpFileParser.ParseFile(filePath);

    public AssociatedRdpFileInspection InspectAssociatedRdpFile(string filePath) =>
        _rdpFileParser.InspectAssociatedFile(filePath);

    public OperationResult CommitImportedRdpProfile(ConnectionProfile profile, string? groupId, bool isFavorite)
    {
        ArgumentNullException.ThrowIfNull(profile);

        if (_config.Connections.Count >= ConfigValidator.MaxConnections)
        {
            var err = $"Cannot import connection: maximum limit of {ConfigValidator.MaxConnections} connections reached.";
            ShowStatus(err, StatusSeverity.Error);
            return OperationResult.Fail(err);
        }

        var candidate = _config.Clone();
        var importedCopy = profile.Clone();
        var nextOrder = candidate.Connections.Count == 0 ? 0 : candidate.Connections.Max(c => c.SortOrder) + 1;
        importedCopy.Id = ConnectionManager.GenerateUniqueConnectionId(candidate);
        importedCopy.GroupId = string.IsNullOrWhiteSpace(groupId) ? null : groupId;
        importedCopy.IsFavorite = isFavorite;
        importedCopy.SortOrder = nextOrder;

        candidate.Connections.Add(importedCopy);

        var (saveValid, _, validationError) = ConfigStore.ValidateAndSerializeForSave(candidate);
        if (!saveValid)
        {
            var err = validationError ?? "Importing this .rdp profile would exceed configuration limits.";
            ShowStatus(err, StatusSeverity.Error);
            return OperationResult.Fail(err);
        }

        _config = candidate;
        var saveResult = SaveConfigSafe();
        RebuildView();
        if (!saveResult.Success)
        {
            return saveResult;
        }

        ShowStatus($"Imported '{importedCopy.DisplayTitle}' from .rdp file.", StatusSeverity.Info);
        return OperationResult.Ok;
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
        // H-001: Single-handle bounded read
        var read = BoundedFileReader.ReadAllUtf8Text(filePath, ConfigPortabilityService.MaxImportJsonBytes);
        if (read.FileNotFound)
        {
            return ConfigImportValidationResult.Failure("Selected configuration file does not exist.");
        }

        if (read.ExceededLimit)
        {
            return ConfigImportValidationResult.Failure("Selected configuration file exceeds maximum size (5 MB).");
        }

        if (!read.Success || read.Text is null)
        {
            return ConfigImportValidationResult.Failure(read.ErrorMessage ?? "Could not read configuration file.");
        }

        return _portabilityService.ParseAndValidateImport(read.Text);
    }

    public (ConfigMergeSummary Summary, OperationResult SaveResult) ApplyConfigurationMerge(RdpDeckConfig validatedImport)
    {
        // FU-003: Merge into a cloned candidate and validate + persist before replacing active config
        // so oversized or limit-exceeding merges never corrupt in-memory state or config.json.
        var candidate = _config.Clone();
        if (!_portabilityService.TryMergeInto(candidate, validatedImport, out var summary, out var mergeError))
        {
            var err = mergeError ?? "Merged configuration exceeds validation limits.";
            ShowStatus($"Configuration merge rejected: {err}", StatusSeverity.Error);
            return (new ConfigMergeSummary(0, 0, 0, 0, 0), OperationResult.Fail(err));
        }

        var (saved, saveError) = _configStore.TrySave(candidate);
        if (!saved)
        {
            var err = saveError ?? "Could not save merged configuration.";
            ShowStatus($"Could not save merged configuration: {err}", StatusSeverity.Error);
            return (new ConfigMergeSummary(0, 0, 0, 0, 0), OperationResult.Fail(err));
        }

        _config = candidate;
        HasPendingConfigSave = false;
        RebuildView();
        ShowStatus(
            $"Merged configuration ({summary.ConnectionsAdded} added, {summary.ConnectionsUpdated} updated, {summary.GroupsAdded} groups added).",
            StatusSeverity.Info);

        return (summary, OperationResult.Ok);
    }

    public OperationResult ApplyConfigurationReplace(RdpDeckConfig validatedImport)
    {
        RdpDeckConfig candidate;
        try
        {
            candidate = _portabilityService.PrepareReplacement(validatedImport);
        }
        catch (InvalidOperationException ex)
        {
            ShowStatus($"Configuration replace rejected: {ex.Message}", StatusSeverity.Error);
            return OperationResult.Fail(ex.Message);
        }

        var (saved, saveError) = _configStore.TrySave(candidate);
        if (!saved)
        {
            var err = saveError ?? "Could not save replacement configuration.";
            ShowStatus($"Could not save replacement configuration: {err}", StatusSeverity.Error);
            return OperationResult.Fail(err);
        }

        _config = candidate;
        HasPendingConfigSave = false;
        _applyTheme?.Invoke(_config.Preferences.Theme);
        NotifyViewPreferenceChanged();
        RebuildView();
        ShowStatus($"Replaced configuration ({_config.Connections.Count} connections loaded).", StatusSeverity.Info);

        return OperationResult.Ok;
    }

    public OperationResult RestoreDefaultSettings()
    {
        _portabilityService.RestoreDefaultPreferences(_config);
        if (_startupManager is not null)
        {
            _startupManager.SetEnabled(false);
        }

        var saveResult = SaveConfigSafe();
        _applyTheme?.Invoke(_config.Preferences.Theme);
        NotifyViewPreferenceChanged();
        RebuildView();
        if (saveResult.Success)
        {
            ShowStatus("Restored default application settings.", StatusSeverity.Info);
        }

        return saveResult;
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
        var saveResult = SaveConfigSafe();
        _applyTheme?.Invoke(_config.Preferences.Theme);
        NotifyViewPreferenceChanged();
        RebuildView();

        if (!saveResult.Success)
        {
            return OperationResult.Fail($"Settings applied in memory, but could not be saved: {saveResult.ErrorMessage}");
        }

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
        _ = SaveConfigSafe();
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

    private (DiscoveryMergeResult Merge, OperationResult SaveResult) RunDiscovery(bool showIfUnchanged)
    {
        var snapshot = _registryReader.ReadCurrentUserHistory();
        var candidate = _config.Clone();
        var merge = _discoveryService.MergeIntoConfig(candidate, snapshot);
        if (merge.AddedCount > 0 || merge.UpdatedCount > 0)
        {
            var (valid, _, validationError) = ConfigStore.ValidateAndSerializeForSave(candidate);
            if (!valid)
            {
                var err = validationError ?? "Discovered connections would exceed configuration limits.";
                ShowStatus($"Could not merge discovered Windows RDC connections: {err}", StatusSeverity.Error);
                return (new DiscoveryMergeResult(0, 0, merge.SkippedInvalidCount, merge.SkippedHiddenCount, merge.Warnings, merge.SkippedExcludedCount),
                    OperationResult.Fail(err));
            }

            _config = candidate;
            return (merge, SaveConfigSafe());
        }

        var saveResult = showIfUnchanged ? SaveConfigSafe() : OperationResult.Ok;
        return (merge, saveResult);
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

        var groupNames = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var g in _config.Groups)
        {
            if (g is not null && !string.IsNullOrWhiteSpace(g.Id))
            {
                groupNames.TryAdd(g.Id, g.Name ?? string.Empty);
            }
        }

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
            _ = SaveConfigSafe();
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

    private OperationResult SaveConfigSafe()
    {
        var (ok, error) = _configStore.TrySave(_config);
        if (ok)
        {
            HasPendingConfigSave = false;
            return OperationResult.Ok;
        }

        HasPendingConfigSave = true;
        ShowStatus($"Could not save configuration: {error}", StatusSeverity.Error);
        return OperationResult.Fail(error ?? "Unknown configuration save failure.");
    }
}
