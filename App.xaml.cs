using System.Threading;
using System.Windows;
using DriveMirror.Services;

namespace DriveMirror;

public partial class App : System.Windows.Application
{
    private const string MutexName = "Global\\DriveMirror_SingleInstance_Mutex_v1";
    private const string WakeEventName = "Global\\DriveMirror_WakeWindow_Event_v1";

    private Mutex? _instanceMutex;
    private EventWaitHandle? _wakeEvent;
    private CancellationTokenSource? _wakeListenerCts;

    private ConfigService? _configService;
    private RcloneClient? _rcloneClient;
    private SyncEngine? _syncEngine;
    private TrayManager? _trayManager;
    private MainWindow? _mainWindow;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _instanceMutex = new Mutex(true, MutexName, out bool isFirstInstance);
        if (!isFirstInstance)
        {
            // Signal the already-running instance to restore its window from tray
            try
            {
                using var wake = EventWaitHandle.OpenExisting(WakeEventName);
                wake.Set();
            }
            catch { }

            Shutdown();
            return;
        }

        _wakeEvent = new EventWaitHandle(false, EventResetMode.AutoReset, WakeEventName);
        _wakeListenerCts = new CancellationTokenSource();
        StartWakeListener(_wakeListenerCts.Token);

        _configService = new ConfigService();
        var config = _configService.Load();
        _rcloneClient = new RcloneClient
        {
            RcloneExecutable = string.IsNullOrWhiteSpace(config.RclonePath) ? "rclone" : config.RclonePath
        };
        _syncEngine = new SyncEngine(_configService, config, _rcloneClient);
        _trayManager = new TrayManager();

        _mainWindow = new MainWindow(_configService, _syncEngine, _trayManager);
        MainWindow = _mainWindow;

        _trayManager.ShowWindowRequested += () => Dispatcher.BeginInvoke(ShowMainWindow);
        _trayManager.SyncAllRequested += () => _ = _syncEngine.SyncAllNowAsync("Synchronizacja z zasobnika");
        _trayManager.TogglePauseRequested += () => Dispatcher.BeginInvoke(() => _mainWindow.ToggleGlobalPause());
        _trayManager.ExitRequested += () => Dispatcher.BeginInvoke(ExitApplicationCompletely);

        _syncEngine.Start();

        bool startMinimized = e.Args.Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));
        if (!startMinimized)
        {
            _mainWindow.Show();
        }
        else
        {
            // Initialize window handle silently so bindings & dispatcher work cleanly
            _mainWindow.Hide();
        }
    }

    private void StartWakeListener(CancellationToken ct)
    {
        Task.Run(() =>
        {
            WaitHandle[] handles = [_wakeEvent!, ct.WaitHandle];
            while (!ct.IsCancellationRequested)
            {
                int index = WaitHandle.WaitAny(handles);
                if (index == 0)
                {
                    Dispatcher.BeginInvoke(ShowMainWindow);
                }
                else
                {
                    break;
                }
            }
        }, ct);
    }

    public void ShowMainWindow()
    {
        if (_mainWindow == null) return;
        if (!_mainWindow.IsVisible)
        {
            _mainWindow.Show();
        }
        if (_mainWindow.WindowState == WindowState.Minimized)
        {
            _mainWindow.WindowState = WindowState.Normal;
        }
        _mainWindow.Activate();
        _mainWindow.Topmost = true;
        _mainWindow.Topmost = false;
        _mainWindow.Focus();
    }

    public void ExitApplicationCompletely()
    {
        _wakeListenerCts?.Cancel();
        _syncEngine?.Dispose();
        _trayManager?.Dispose();
        _mainWindow?.AllowRealClose();
        _mainWindow?.Close();

        try { _wakeEvent?.Dispose(); } catch { }
        try { _instanceMutex?.ReleaseMutex(); _instanceMutex?.Dispose(); } catch { }

        Shutdown();
    }
}
