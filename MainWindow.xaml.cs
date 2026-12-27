using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
using DriveMirror.Dialogs;
using DriveMirror.Helpers;
using DriveMirror.Models;
using DriveMirror.Services;

namespace DriveMirror;

public partial class MainWindow : Window
{
    private readonly ConfigService _configService;
    private readonly SyncEngine _engine;
    private readonly TrayManager _tray;

    private readonly ObservableCollection<SyncPairViewModel> _pairs = [];
    private readonly ObservableCollection<LogEntry> _logs = [];
    private bool _allowRealClose;

    public MainWindow(ConfigService configService, SyncEngine engine, TrayManager tray)
    {
        InitializeComponent();
        WindowHelper.EnableDarkTitleBar(this);

        _configService = configService;
        _engine = engine;
        _tray = tray;

        PairsItemsControl.ItemsSource = _pairs;
        LogListBox.ItemsSource = _logs;

        foreach (var pairCfg in _engine.Config.Pairs)
        {
            _pairs.Add(new SyncPairViewModel(pairCfg));
        }

        _engine.AttachPairs(_pairs);
        _engine.LogAdded += OnEngineLogAdded;
        _engine.StatusChanged += OnEngineStatusChanged;

        UpdateEmptyState();
        RefreshGlobalHeaderAndTray();

        Loaded += async (_, _) => await CheckRcloneBannerAsync();
    }

    public void AllowRealClose() => _allowRealClose = true;

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_allowRealClose && _engine.Config.MinimizeToTrayOnClose)
        {
            e.Cancel = true;
            Hide();
            _tray.ShowMinimizedHintOnce();
            return;
        }

        if (!_allowRealClose)
        {
            e.Cancel = true;
            ((App)System.Windows.Application.Current).ExitApplicationCompletely();
            return;
        }

        base.OnClosing(e);
    }

    private async Task CheckRcloneBannerAsync()
    {
        var (ok, text) = await _engine.Rclone.CheckVersionAsync();
        if (!ok)
        {
            RcloneWarningText.Text = $"Nie wykryto narzędzia rclone ({text}). Wskaż ścieżkę do rclone.exe w Ustawieniach.";
            RcloneWarningBanner.Visibility = Visibility.Visible;
        }
        else
        {
            RcloneWarningBanner.Visibility = Visibility.Collapsed;
            SubtitleText.Text = $"Dwukierunkowa synchronizacja w tle (PC ⇄ Google Drive) • {text}";
        }
    }

    private void UpdateEmptyState()
    {
        bool hasPairs = _pairs.Count > 0;
        EmptyStatePanel.Visibility = hasPairs ? Visibility.Collapsed : Visibility.Visible;
        PairsScrollViewer.Visibility = hasPairs ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnEngineLogAdded(LogEntry entry)
    {
        Dispatcher.BeginInvoke(() =>
        {
            _logs.Insert(0, entry);
            while (_logs.Count > 250)
            {
                _logs.RemoveAt(_logs.Count - 1);
            }
            LogCountText.Text = $" ({_logs.Count})";
        });
    }

    private void OnEngineStatusChanged()
    {
        Dispatcher.BeginInvoke(RefreshGlobalHeaderAndTray);
    }

    private void RefreshGlobalHeaderAndTray()
    {
        var status = _engine.GetGlobalStatus();
        int activeCount = _pairs.Count(p => p.Config.Enabled);

        _tray.UpdateStatus(status, activeCount);

        switch (status)
        {
            case GlobalEngineStatus.Syncing:
                GlobalStatusBadge.Background = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#173452"));
                GlobalStatusText.Foreground = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#60A5FA"));
                GlobalStatusText.Text = "⟳ Synchronizacja…";
                break;

            case GlobalEngineStatus.Paused:
                GlobalStatusBadge.Background = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#2A2E37"));
                GlobalStatusText.Foreground = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#9CA3AF"));
                GlobalStatusText.Text = "⏸ Wstrzymano";
                break;

            case GlobalEngineStatus.HasErrors:
                GlobalStatusBadge.Background = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#4A1B20"));
                GlobalStatusText.Foreground = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#F87171"));
                GlobalStatusText.Text = "⚠ Wymaga uwagi";
                break;

            default:
                GlobalStatusBadge.Background = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#163A2B"));
                GlobalStatusText.Foreground = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#4ADE80"));
                GlobalStatusText.Text = activeCount > 0 ? $"● Aktywny ({activeCount})" : "● Gotowy";
                break;
        }

        GlobalPauseButton.Content = _engine.GlobalPaused ? "▶ Wznów" : "⏸ Wstrzymaj";
    }

    private void SaveConfig()
    {
        _engine.Config.Pairs = _pairs.Select(p => p.Config).ToList();
        _configService.Save(_engine.Config);
    }

    private void AddPairButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new PairDialog(_engine.Rclone, existing: null) { Owner = this };
        if (dialog.ShowDialog() == true && dialog.ResultPair != null)
        {
            var vm = new SyncPairViewModel(dialog.ResultPair);
            _pairs.Add(vm);
            SaveConfig();
            UpdateEmptyState();
            _engine.AddOrUpdatePair(vm, triggerInitialSync: true);
        }
    }

    private void EditPair_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { Tag: SyncPairViewModel vm }) return;

        var oldLocal = vm.Config.LocalPath;
        var oldRemote = vm.Config.FullRemoteSpec;
        var oldMode = vm.Config.Mode;

        var dialog = new PairDialog(_engine.Rclone, existing: vm.Config) { Owner = this };
        if (dialog.ShowDialog() == true && dialog.ResultPair != null)
        {
            vm.Config.Name = dialog.ResultPair.Name;
            vm.Config.LocalPath = dialog.ResultPair.LocalPath;
            vm.Config.RemoteName = dialog.ResultPair.RemoteName;
            vm.Config.RemotePath = dialog.ResultPair.RemotePath;
            vm.Config.Mode = dialog.ResultPair.Mode;
            vm.Config.PollIntervalOverrideSeconds = dialog.ResultPair.PollIntervalOverrideSeconds;
            vm.RefreshConfigBindings();

            bool pathChanged =
                !string.Equals(oldLocal, vm.Config.LocalPath, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(oldRemote, vm.Config.FullRemoteSpec, StringComparison.OrdinalIgnoreCase) ||
                oldMode != vm.Config.Mode;

            if (pathChanged)
            {
                _configService.DeletePairWorkDir(vm.Id);
            }

            SaveConfig();
            _engine.AddOrUpdatePair(vm, triggerInitialSync: pathChanged);
        }
    }

    private void DeletePair_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { Tag: SyncPairViewModel vm }) return;

        var answer = System.Windows.MessageBox.Show(
            this,
            $"Czy na pewno usunąć parę „{vm.DisplayName}” z listy synchronizacji?\n\nTwoje pliki na komputerze i na Google Drive NIE zostaną usunięte.",
            "Usuń parę folderów",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (answer != MessageBoxResult.Yes) return;

        _engine.RemovePair(vm.Id);
        _pairs.Remove(vm);
        SaveConfig();
        UpdateEmptyState();
        RefreshGlobalHeaderAndTray();
    }

    private void SyncPairNow_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { Tag: SyncPairViewModel vm }) return;
        _ = _engine.SyncPairNowAsync(vm.Id, "Ręczna synchronizacja");
    }

    private void ResyncPair_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { Tag: SyncPairViewModel vm }) return;

        var answer = System.Windows.MessageBox.Show(
            this,
            $"Wykonać ponowną inicjalizację (Resync) dla „{vm.DisplayName}”?\n\nPołączy to pliki z obu stron, zachowując nowsze wersje w razie konfliktu.",
            "Potwierdź Resync",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (answer == MessageBoxResult.Yes)
        {
            _ = _engine.SyncPairNowAsync(vm.Id, "Ręczny Resync", forceResync: true);
        }
    }

    private void ForceSyncPair_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { Tag: SyncPairViewModel vm }) return;

        var answer = System.Windows.MessageBox.Show(
            this,
            $"Czy na pewno wymusić synchronizację z pominięciem limitu 50% usuniętych plików dla „{vm.DisplayName}”?",
            "Potwierdź wymuszenie synchronizacji",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (answer == MessageBoxResult.Yes)
        {
            _ = _engine.SyncPairNowAsync(vm.Id, "Wymuszona synchronizacja", forceMaxDelete: true);
        }
    }

    private void TogglePairPause_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { Tag: SyncPairViewModel vm }) return;
        _engine.SetPairEnabled(vm.Id, !vm.Config.Enabled);
        SaveConfig();
    }

    private void OpenLocalFolder_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { Tag: SyncPairViewModel vm }) return;

        if (Directory.Exists(vm.LocalPath))
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{vm.LocalPath}\"") { UseShellExecute = true });
        }
        else
        {
            System.Windows.MessageBox.Show(
                this,
                $"Folder nie istnieje:\n{vm.LocalPath}",
                "Brak folderu",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private void SyncAllButton_Click(object sender, RoutedEventArgs e)
    {
        _ = _engine.SyncAllNowAsync("Ręczna synchronizacja wszystkich par");
    }

    private void GlobalPauseButton_Click(object sender, RoutedEventArgs e)
    {
        ToggleGlobalPause();
    }

    public void ToggleGlobalPause()
    {
        _engine.SetGlobalPaused(!_engine.GlobalPaused);
        RefreshGlobalHeaderAndTray();
    }

    private async void SettingsButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SettingsDialog(_engine.Config, _engine.Rclone) { Owner = this };
        if (dialog.ShowDialog() == true && dialog.UpdatedConfig != null)
        {
            dialog.UpdatedConfig.Pairs = _pairs.Select(p => p.Config).ToList();
            _engine.UpdateConfig(dialog.UpdatedConfig);
            await CheckRcloneBannerAsync();
        }
    }

    private void ClearLogs_Click(object sender, RoutedEventArgs e)
    {
        _logs.Clear();
        LogCountText.Text = " (0)";
    }
}
