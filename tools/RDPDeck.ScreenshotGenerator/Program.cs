using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using RDPDeck.Core.History;
using RDPDeck.Core.Models;
using RDPDeck.Core.Storage;
using RDPDeck.Services;
using RDPDeck.ViewModels;
using RDPDeck.Views;

namespace RDPDeck.ScreenshotGenerator;

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // Enable deterministic WPF rendering in headless Windows CI sessions (Session 0 / no GPU)
        AppContext.SetSwitch("Switch.System.Windows.Media.ShouldNotRenderInNonInteractiveWindowStation", false);
        AppContext.SetSwitch("Switch.System.Windows.Media.ShouldRenderEvenWhenNoDisplayDevicesAreAvailable", true);
        RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;

        var outputDir = Path.GetFullPath("artifacts/screenshots");
        var dpiScale = 2.0;

        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--output" && i + 1 < args.Length)
            {
                outputDir = Path.GetFullPath(args[++i]);
            }
            else if (args[i] == "--dpi-scale" && i + 1 < args.Length
                     && double.TryParse(args[++i], CultureInfo.InvariantCulture, out var parsedScale)
                     && parsedScale is >= 1.0 and <= 3.0)
            {
                dpiScale = parsedScale;
            }
        }

        Console.WriteLine($"RDPDeck Screenshot Generator (SoftwareOnly, DPI scale={dpiScale:F2} -> {96.0 * dpiScale:F0} DPI)");
        Console.WriteLine($"Output directory: {outputDir}");
        Directory.CreateDirectory(outputDir);

        var tempRoot = Path.Combine(Path.GetTempPath(), $"RDPDeck-Demo-{Guid.NewGuid():N}");
        if (Directory.Exists(tempRoot))
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { /* ignore */ }
        }
        var tempConfigDir = Path.Combine(tempRoot, "RDPDeck");
        var tempBackupDir = Path.Combine(tempConfigDir, "Backups", "RdcHistory");

        try
        {
            // Initialize the real RDPDeck.App resource dictionaries without triggering OnStartup
            var app = new RDPDeck.App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            app.InitializeComponent();

            // Seed strictly fictional synthetic config & local backup fixtures
            var configStore = new ConfigStore(tempConfigDir);
            var demoConfig = SyntheticDemoData.BuildDemoConfig();
            configStore.Save(demoConfig);

            var backupStore = new RdcHistoryBackupStore(tempBackupDir);
            backupStore.CreateBackup(new RdcHistoryBackupDocument
            {
                DeletedAtUtc = DateTimeOffset.UtcNow.AddHours(-3),
                TargetEndpoint = "old-test-09.corp.example",
                FriendlyName = "Old Test Host",
                Entries =
                [
                    new RdcHistoryBackupEntry
                    {
                        ValueName = "MRU7",
                        ValueKind = RdcMruValueKind.String,
                        EndpointValue = "old-test-09.corp.example"
                    }
                ]
            });

            var mruStore = new SyntheticDemoData.FakeMruRegistryStore();
            var historyManager = new RdcHistoryManager(mruStore, backupStore);
            var processInspector = new SyntheticDemoData.FakeProcessInspector(isMstscRunning: true);

            using var themeManager = new ThemeManager();
            var viewModel = new MainViewModel(
                configStore,
                new SyntheticDemoData.FakeRegistryReader(),
                new SyntheticDemoData.NoOpLauncher(),
                startupManager: null,
                applyTheme: pref => themeManager.ApplyTheme(pref),
                historyManager: historyManager,
                backupStore: backupStore,
                processInspector: processInspector);

            viewModel.Initialize();

            var mainWindow = new MainWindow(viewModel, themeManager)
            {
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = 0,
                Top = 0,
                Width = 1024,
                Height = 760,
                ShowActivated = false
            };

            ScreenshotCapturer.PrepareWindowForHeadlessCapture(mainWindow);
            app.MainWindow = mainWindow;
            mainWindow.Show();
            ScreenshotCapturer.WaitForFullRender(300);

            // Probe Win32 PrintWindow support in this environment for diagnostic reporting
            var (printWinOk, printWinDiag) = ScreenshotCapturer.ProbeNativePrintWindow(mainWindow);
            Console.WriteLine($"[Diagnostic] Native PrintWindow(PW_RENDERFULLCONTENT): supported={printWinOk} ({printWinDiag})");

            var results = new List<CaptureMetrics>();

            // 1. Main dashboard — Light Mode (Grid view)
            themeManager.ApplyTheme(ThemePreference.Light);
            viewModel.ViewMode = ViewMode.Grid;
            results.Add(LogCapture(ScreenshotCapturer.CaptureWindowClient(
                mainWindow,
                Path.Combine(outputDir, "01-main-light.png"),
                dpiScale)));

            // 2. Main dashboard — Dark Mode (Grid view)
            themeManager.ApplyTheme(ThemePreference.Dark);
            results.Add(LogCapture(ScreenshotCapturer.CaptureWindowClient(
                mainWindow,
                Path.Combine(outputDir, "02-main-dark.png"),
                dpiScale)));

            // 3. Compact list view (Light Mode)
            themeManager.ApplyTheme(ThemePreference.Light);
            viewModel.ViewMode = ViewMode.List;
            results.Add(LogCapture(ScreenshotCapturer.CaptureWindowClient(
                mainWindow,
                Path.Combine(outputDir, "03-compact-list.png"),
                dpiScale)));

            // 4. Connection context menu (Light Mode, Grid view, real ContextMenu on Engineering Dev Box)
            viewModel.ViewMode = ViewMode.Grid;
            ScreenshotCapturer.WaitForFullRender(200);
            var targetTileButton = FindTileButton(mainWindow, "conn-dev-01")
                ?? throw new InvalidOperationException("Could not find rendered tile button for 'conn-dev-01'.");
            results.Add(LogCapture(ScreenshotCapturer.CaptureWindowWithOpenContextMenu(
                mainWindow,
                targetTileButton,
                Path.Combine(outputDir, "04-context-menu.png"),
                dpiScale)));

            // 5. Add/Edit Connection dialog (editing DMZ Jump Bastion with Optional Native RDC Settings expanded)
            var bastionProfile = viewModel.Config.Connections.Single(c => c.Id == "conn-bastion");
            var editorDialog = new ConnectionEditorDialog(viewModel, bastionProfile, themeManager)
            {
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = 60,
                Top = 10,
                Width = 580,
                Height = 740,
                ShowActivated = false
            };
            ScreenshotCapturer.PrepareWindowForHeadlessCapture(editorDialog);
            editorDialog.Show();
            results.Add(LogCapture(ScreenshotCapturer.CaptureWindowClient(
                editorDialog,
                Path.Combine(outputDir, "05-connection-editor.png"),
                dpiScale)));
            editorDialog.Close();

            // 6. Settings dialog (showing Appearance, Behavior, Portability, and Windows RDC History & Recovery)
            var settingsDialog = new SettingsDialog(viewModel, themeManager)
            {
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = 60,
                Top = 10,
                Width = 600,
                Height = 740,
                ShowActivated = false
            };
            ScreenshotCapturer.PrepareWindowForHeadlessCapture(settingsDialog);
            settingsDialog.Show();
            results.Add(LogCapture(ScreenshotCapturer.CaptureWindowClient(
                settingsDialog,
                Path.Combine(outputDir, "06-settings-dialog.png"),
                dpiScale)));
            settingsDialog.Close();

            // 7. Windows RDC history removal confirmation dialog (multi-MRU notice + open mstsc.exe warning)
            var devProfile = viewModel.Config.Connections.Single(c => c.Id == "conn-dev-01");
            var matchingEntries = viewModel.FindMatchingWindowsMruEntries(devProfile);
            var confirmDialog = new ConfirmRemoveRdcHistoryDialog(
                devProfile.FriendlyName,
                devProfile.OriginalEndpoint,
                matchingEntries,
                isMstscRunning: true,
                themeManager)
            {
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = 100,
                Top = 80,
                ShowActivated = false
            };
            ScreenshotCapturer.PrepareWindowForHeadlessCapture(confirmDialog);
            confirmDialog.Show();
            results.Add(LogCapture(ScreenshotCapturer.CaptureWindowClient(
                confirmDialog,
                Path.Combine(outputDir, "07-confirm-remove-rdc-history.png"),
                dpiScale)));
            confirmDialog.Close();

            mainWindow.Close();
            Dispatcher.CurrentDispatcher.InvokeShutdown();

            Console.WriteLine($"SUCCESS: Generated and verified {results.Count} high-resolution PNG screenshots.");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"ERROR: Screenshot generation failed: {ex}");
            return 1;
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                try { Directory.Delete(tempRoot, recursive: true); } catch { /* ignore cleanup failure */ }
            }
        }
    }

    private static CaptureMetrics LogCapture(CaptureMetrics m)
    {
        Console.WriteLine(
            $"  [OK] {m.FileName,-38} {m.PixelWidth}x{m.PixelHeight}  {m.FileBytes / 1024.0,6:F1} KB  " +
            $"colors={m.QuantizedColorBuckets,4}  opaque={m.OpaqueRatio:P1}  nonBg={m.NonDominantRatio:P1}");
        return m;
    }

    private static Button? FindTileButton(DependencyObject root, string connectionId)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is Button btn && btn.DataContext is ConnectionTileViewModel vm
                && string.Equals(vm.Id, connectionId, StringComparison.Ordinal)
                && btn.ContextMenu is not null)
            {
                return btn;
            }

            var nested = FindTileButton(child, connectionId);
            if (nested is not null)
            {
                return nested;
            }
        }

        return null;
    }
}
