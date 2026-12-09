using System.Windows;
using RDPDeck.Core.History;
using RDPDeck.Core.Storage;
using RDPDeck.Services;
using RDPDeck.ViewModels;
using RDPDeck.Windows.Integration;
using RDPDeck.Windows.Launching;
using RDPDeck.Windows.Registry;

namespace RDPDeck;

public partial class App : Application
{
    private ThemeManager? _themeManager;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _themeManager = new ThemeManager();
        var configStore = new ConfigStore();
        var registryReader = new WindowsRdcRegistryReader();
        var launcher = new WindowsMstscLauncher();
        launcher.CleanupStaleLaunchFiles();
        var startupManager = new WindowsStartupManager();

        var mruStore = new WindowsRdcMruRegistryStore();
        var backupStore = new RdcHistoryBackupStore();
        var processInspector = new WindowsRdcProcessInspector();
        var historyManager = new RdcHistoryManager(
            mruStore,
            backupStore,
            processInspector: processInspector,
            crossProcessLockFactory: () => mruStore.AcquireCrossProcessLock(),
            requireTransactionalMutations: true);

        var viewModel = new MainViewModel(
            configStore,
            registryReader,
            launcher,
            startupManager,
            pref => _themeManager.ApplyTheme(pref),
            historyManager,
            backupStore,
            processInspector);

        viewModel.Initialize();

        var mainWindow = new MainWindow(viewModel, _themeManager);
        MainWindow = mainWindow;
        mainWindow.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _themeManager?.Dispose();
        base.OnExit(e);
    }
}
