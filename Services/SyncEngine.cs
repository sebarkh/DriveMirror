using System.Collections.Concurrent;
using System.IO;
using System.Text.RegularExpressions;
using DriveMirror.Models;

namespace DriveMirror.Services;

public enum GlobalEngineStatus
{
    Idle,
    Syncing,
    Paused,
    HasErrors
}

public class SyncEngine : IDisposable
{
    private readonly ConfigService _configService;
    private readonly RcloneClient _rclone;
    private readonly ConcurrentDictionary<string, PairRuntime> _runtimes = new();
    private readonly CancellationTokenSource _shutdownCts = new();

    private AppConfig _config;
    private PeriodicTimer? _pollTicker;
    private Task? _pollLoopTask;
    private bool _globalPaused;
    private bool _disposed;

    public event Action<LogEntry>? LogAdded;
    public event Action? StatusChanged;

    public AppConfig Config => _config;
    public RcloneClient Rclone => _rclone;
    public bool GlobalPaused => _globalPaused;

    public SyncEngine(ConfigService configService, AppConfig config, RcloneClient rclone)
    {
        _configService = configService;
        _config = config;
        _rclone = rclone;
        _rclone.RcloneExecutable = string.IsNullOrWhiteSpace(config.RclonePath) ? "rclone" : config.RclonePath;
    }

    public void AttachPairs(IEnumerable<SyncPairViewModel> pairs)
    {
        var activeIds = new HashSet<string>();
        foreach (var vm in pairs)
        {
            activeIds.Add(vm.Id);
            if (_runtimes.TryGetValue(vm.Id, out var existing))
            {
                existing.ViewModel = vm;
                ConfigureWatcher(existing);
            }
            else
            {
                var rt = new PairRuntime(vm);
                _runtimes[vm.Id] = rt;
                ConfigureWatcher(rt);
            }
        }

        foreach (var oldId in _runtimes.Keys.Where(id => !activeIds.Contains(id)).ToList())
        {
            if (_runtimes.TryRemove(oldId, out var removed))
            {
                removed.Dispose();
            }
        }

        StatusChanged?.Invoke();
    }

    public void Start()
    {
        if (_pollLoopTask != null) return;

        _pollTicker = new PeriodicTimer(TimeSpan.FromSeconds(1));
        _pollLoopTask = Task.Run(PollLoopAsync);
        EmitLog("INFO", "System", "Silnik synchronizacji uruchomiony w tle.");

        // Trigger initial check shortly after startup
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(1500, _shutdownCts.Token);
                if (!_globalPaused)
                {
                    await SyncAllNowAsync("Start aplikacji");
                }
            }
            catch (OperationCanceledException) { }
        });
    }

    public void UpdateConfig(AppConfig updated)
    {
        _config = updated;
        _rclone.RcloneExecutable = string.IsNullOrWhiteSpace(updated.RclonePath) ? "rclone" : updated.RclonePath;
        _configService.Save(updated);

        foreach (var rt in _runtimes.Values)
        {
            ConfigureWatcher(rt);
        }

        EmitLog("INFO", "System", $"Zaktualizowano ustawienia (interwał sprawdzania: {_config.PollIntervalSeconds} s).");
        StatusChanged?.Invoke();
    }

    public void AddOrUpdatePair(SyncPairViewModel vm, bool triggerInitialSync)
    {
        if (_runtimes.TryGetValue(vm.Id, out var existing))
        {
            existing.ViewModel = vm;
            existing.NextPollUtc = DateTime.UtcNow.AddSeconds(GetPollIntervalSeconds(vm.Config));
            ConfigureWatcher(existing);
        }
        else
        {
            var rt = new PairRuntime(vm)
            {
                NextPollUtc = DateTime.UtcNow.AddSeconds(GetPollIntervalSeconds(vm.Config))
            };
            _runtimes[vm.Id] = rt;
            ConfigureWatcher(rt);
        }

        StatusChanged?.Invoke();

        if (triggerInitialSync && vm.Config.Enabled && !_globalPaused)
        {
            _ = SyncPairNowAsync(vm.Id, reason: "Nowa / zmieniona para");
        }
    }

    public void RemovePair(string pairId)
    {
        if (_runtimes.TryRemove(pairId, out var rt))
        {
            rt.Dispose();
        }
        _configService.DeletePairWorkDir(pairId);
        StatusChanged?.Invoke();
    }

    public void SetGlobalPaused(bool paused)
    {
        _globalPaused = paused;
        EmitLog("INFO", "System", paused ? "Wstrzymano synchronizację wszystkich par." : "Wznowiono synchronizację.");

        foreach (var rt in _runtimes.Values)
        {
            if (paused)
            {
                rt.CancelDebounce();
                if (rt.ViewModel.State != PairSyncState.Syncing)
                {
                    UpdateVm(rt.ViewModel, PairSyncState.Paused, "Wstrzymano (globalnie)", null, null);
                }
            }
            else
            {
                if (rt.ViewModel.Config.Enabled && rt.ViewModel.State == PairSyncState.Paused)
                {
                    UpdateVm(rt.ViewModel, PairSyncState.Idle, "Oczekuje", null, null);
                    rt.NextPollUtc = DateTime.UtcNow.AddSeconds(3);
                }
            }
        }

        StatusChanged?.Invoke();
    }

    public void SetPairEnabled(string pairId, bool enabled)
    {
        if (!_runtimes.TryGetValue(pairId, out var rt)) return;

        rt.ViewModel.Config.Enabled = enabled;
        rt.ViewModel.RefreshConfigBindings();
        ConfigureWatcher(rt);

        if (!enabled)
        {
            rt.CancelDebounce();
            UpdateVm(rt.ViewModel, PairSyncState.Paused, "Wstrzymano", null, null);
            EmitLog("INFO", rt.ViewModel.DisplayName, "Synchronizacja tej pary została wstrzymana.");
        }
        else
        {
            UpdateVm(rt.ViewModel, PairSyncState.Idle, "Oczekuje", null, null);
            rt.NextPollUtc = DateTime.UtcNow.AddSeconds(2);
            EmitLog("INFO", rt.ViewModel.DisplayName, "Wznowiono synchronizację pary.");
        }

        StatusChanged?.Invoke();
    }

    public Task SyncAllNowAsync(string reason = "Ręczna synchronizacja")
    {
        var tasks = _runtimes.Values
            .Where(rt => rt.ViewModel.Config.Enabled)
            .Select(rt => SyncPairInternalAsync(rt, reason, forceResync: false, forceMaxDelete: false))
            .ToList();

        return Task.WhenAll(tasks);
    }

    public Task SyncPairNowAsync(
        string pairId,
        string reason = "Ręczna synchronizacja",
        bool forceResync = false,
        bool forceMaxDelete = false)
    {
        if (!_runtimes.TryGetValue(pairId, out var rt)) return Task.CompletedTask;
        return SyncPairInternalAsync(rt, reason, forceResync, forceMaxDelete);
    }

    public GlobalEngineStatus GetGlobalStatus()
    {
        if (_globalPaused) return GlobalEngineStatus.Paused;
        if (_runtimes.Values.Any(r => r.ViewModel.State == PairSyncState.Syncing)) return GlobalEngineStatus.Syncing;
        if (_runtimes.Values.Any(r => r.ViewModel.State is PairSyncState.Error or PairSyncState.NeedsResync or PairSyncState.NeedsForce))
            return GlobalEngineStatus.HasErrors;
        return GlobalEngineStatus.Idle;
    }

    private async Task PollLoopAsync()
    {
        try
        {
            while (_pollTicker != null && await _pollTicker.WaitForNextTickAsync(_shutdownCts.Token))
            {
                if (_globalPaused) continue;

                var now = DateTime.UtcNow;
                foreach (var rt in _runtimes.Values)
                {
                    if (!rt.ViewModel.Config.Enabled) continue;
                    if (rt.IsSyncing) continue;

                    // Do not auto-poll pairs stuck in NeedsResync/NeedsForce so we don't spam errors
                    if (rt.ViewModel.State is PairSyncState.NeedsResync or PairSyncState.NeedsForce)
                        continue;

                    if (now >= rt.NextPollUtc)
                    {
                        rt.NextPollUtc = now.AddSeconds(GetPollIntervalSeconds(rt.ViewModel.Config));
                        _ = SyncPairInternalAsync(rt, "Sprawdzanie Google Drive", forceResync: false, forceMaxDelete: false);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown
        }
    }

    private int GetPollIntervalSeconds(SyncPairConfig pair)
    {
        var val = pair.PollIntervalOverrideSeconds ?? _config.PollIntervalSeconds;
        return Math.Max(15, val);
    }

    private void ConfigureWatcher(PairRuntime rt)
    {
        rt.StopWatcher();

        if (!rt.ViewModel.Config.Enabled) return;
        if (string.IsNullOrWhiteSpace(rt.ViewModel.Config.LocalPath)) return;
        if (!Directory.Exists(rt.ViewModel.Config.LocalPath)) return;

        try
        {
            var watcher = new FileSystemWatcher(rt.ViewModel.Config.LocalPath)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName
                               | NotifyFilters.DirectoryName
                               | NotifyFilters.LastWrite
                               | NotifyFilters.Size
                               | NotifyFilters.CreationTime,
                InternalBufferSize = 65536
            };

            FileSystemEventHandler onChange = (_, e) => OnLocalFileEvent(rt, e.FullPath, e.ChangeType.ToString());
            RenamedEventHandler onRename = (_, e) => OnLocalFileEvent(rt, e.FullPath, "Renamed");

            watcher.Changed += onChange;
            watcher.Created += onChange;
            watcher.Deleted += onChange;
            watcher.Renamed += onRename;
            watcher.Error += (_, e) =>
            {
                EmitLog("WARN", rt.ViewModel.DisplayName, $"Ostrzeżenie obserwatora plików: {e.GetException()?.Message}");
            };

            watcher.EnableRaisingEvents = true;
            rt.Watcher = watcher;
        }
        catch (Exception ex)
        {
            EmitLog("WARN", rt.ViewModel.DisplayName, $"Nie można uruchomić monitorowania folderu lokalnego: {ex.Message}");
        }
    }

    private void OnLocalFileEvent(PairRuntime rt, string fullPath, string changeKind)
    {
        if (_disposed || _globalPaused || !rt.ViewModel.Config.Enabled) return;

        // Ignore events generated while rclone itself is writing to the local directory
        if (rt.IsSyncing) return;
        if ((DateTime.UtcNow - rt.LastSyncFinishedUtc).TotalSeconds < 2.5) return;

        var fileName = Path.GetFileName(fullPath);
        if (MatchesExclude(fileName, _config.ExcludePatterns)) return;

        if (rt.ViewModel.State != PairSyncState.PendingLocal && rt.ViewModel.State != PairSyncState.Syncing)
        {
            UpdateVm(rt.ViewModel, PairSyncState.PendingLocal, "Wykryto zmianę na PC…", null, null);
        }

        rt.ScheduleDebounce(TimeSpan.FromSeconds(Math.Max(1, _config.LocalDebounceSeconds)), async () =>
        {
            if (_disposed || _globalPaused || !rt.ViewModel.Config.Enabled) return;
            await SyncPairInternalAsync(rt, $"Zmiana lokalna ({fileName})", forceResync: false, forceMaxDelete: false);
        });
    }

    private async Task SyncPairInternalAsync(PairRuntime rt, string reason, bool forceResync, bool forceMaxDelete)
    {
        if (_disposed) return;

        // Prevent overlapping syncs for the same pair
        if (!await rt.SyncLock.WaitAsync(0))
        {
            return;
        }

        rt.CancelDebounce();
        rt.IsSyncing = true;
        UpdateVm(rt.ViewModel, PairSyncState.Syncing, "Synchronizacja…", null, null);
        StatusChanged?.Invoke();

        try
        {
            var workDir = _configService.GetPairWorkDir(rt.ViewModel.Id);
            var isManualOrLocal = !reason.Equals("Sprawdzanie Google Drive", StringComparison.Ordinal);

            if (isManualOrLocal)
            {
                EmitLog("SYNC", rt.ViewModel.DisplayName, $"Start ({reason})…");
            }

            var result = await _rclone.RunPairSyncAsync(
                rt.ViewModel.Config,
                _config,
                workDir,
                forceResync,
                forceMaxDelete,
                _shutdownCts.Token);

            rt.LastSyncFinishedUtc = DateTime.UtcNow;
            rt.NextPollUtc = DateTime.UtcNow.AddSeconds(GetPollIntervalSeconds(rt.ViewModel.Config));

            switch (result.Kind)
            {
                case SyncOutcomeKind.Success:
                    UpdateVm(rt.ViewModel, PairSyncState.Synced, "Zsynchronizowano", result.Summary, string.Empty, DateTime.Now);
                    if (isManualOrLocal || result.CopiedNew > 0 || result.CopiedUpdated > 0 || result.Deleted > 0)
                    {
                        EmitLog("OK", rt.ViewModel.DisplayName, result.Summary);
                    }
                    break;

                case SyncOutcomeKind.NeedsResync:
                    UpdateVm(rt.ViewModel, PairSyncState.NeedsResync, "Wymaga Resync", result.Summary, result.ErrorDetail);
                    EmitLog("WARN", rt.ViewModel.DisplayName, $"{result.Summary}: {result.ErrorDetail}");
                    break;

                case SyncOutcomeKind.NeedsForce:
                    UpdateVm(rt.ViewModel, PairSyncState.NeedsForce, "Ochrona usuwania", result.Summary, result.ErrorDetail);
                    EmitLog("WARN", rt.ViewModel.DisplayName, $"{result.Summary}: {result.ErrorDetail}");
                    break;

                case SyncOutcomeKind.Cancelled:
                    UpdateVm(rt.ViewModel, PairSyncState.Idle, "Anulowano", "Anulowano", null);
                    break;

                default:
                    UpdateVm(rt.ViewModel, PairSyncState.Error, "Błąd", result.Summary, result.ErrorDetail);
                    EmitLog("ERR", rt.ViewModel.DisplayName, $"{result.Summary}: {result.ErrorDetail}");
                    break;
            }
        }
        catch (Exception ex)
        {
            rt.LastSyncFinishedUtc = DateTime.UtcNow;
            UpdateVm(rt.ViewModel, PairSyncState.Error, "Błąd", "Wyjątek podczas synchronizacji", ex.Message);
            EmitLog("ERR", rt.ViewModel.DisplayName, $"Wyjątek: {ex.Message}");
        }
        finally
        {
            rt.IsSyncing = false;
            rt.SyncLock.Release();
            StatusChanged?.Invoke();
        }
    }

    private static void UpdateVm(
        SyncPairViewModel vm,
        PairSyncState state,
        string statusText,
        string? summary,
        string? error,
        DateTime? syncedAt = null)
    {
        var app = System.Windows.Application.Current;
        void Apply()
        {
            vm.State = state;
            vm.StatusText = statusText;
            if (summary != null) vm.LastSummary = summary;
            if (error != null) vm.LastError = string.IsNullOrEmpty(error) ? null : error;
            if (syncedAt.HasValue) vm.LastSyncedAt = syncedAt.Value;
        }

        if (app?.Dispatcher != null && !app.Dispatcher.CheckAccess())
        {
            app.Dispatcher.BeginInvoke(Apply);
        }
        else
        {
            Apply();
        }
    }

    private void EmitLog(string level, string pairName, string message)
    {
        LogAdded?.Invoke(new LogEntry
        {
            Timestamp = DateTime.Now,
            Level = level,
            PairName = pairName,
            Message = message
        });
    }

    private static bool MatchesExclude(string fileName, List<string> patterns)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return false;

        foreach (var raw in patterns)
        {
            var pattern = raw?.Trim();
            if (string.IsNullOrWhiteSpace(pattern)) continue;

            try
            {
                var regexPattern = "^" + Regex.Escape(pattern).Replace("\\*", ".*").Replace("\\?", ".") + "$";
                if (Regex.IsMatch(fileName, regexPattern, RegexOptions.IgnoreCase))
                {
                    return true;
                }
            }
            catch { }
        }
        return false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _shutdownCts.Cancel();
        _pollTicker?.Dispose();
        _rclone.KillAllActive();

        foreach (var rt in _runtimes.Values)
        {
            rt.Dispose();
        }
        _runtimes.Clear();
        _shutdownCts.Dispose();
    }

    private sealed class PairRuntime : IDisposable
    {
        public SyncPairViewModel ViewModel { get; set; }
        public FileSystemWatcher? Watcher { get; set; }
        public SemaphoreSlim SyncLock { get; } = new(1, 1);
        public volatile bool IsSyncing;
        public DateTime LastSyncFinishedUtc { get; set; } = DateTime.MinValue;
        public DateTime NextPollUtc { get; set; } = DateTime.UtcNow.AddSeconds(60);

        private readonly object _debounceGate = new();
        private CancellationTokenSource? _debounceCts;

        public PairRuntime(SyncPairViewModel vm)
        {
            ViewModel = vm;
        }

        public void ScheduleDebounce(TimeSpan delay, Func<Task> action)
        {
            CancellationToken token;
            lock (_debounceGate)
            {
                _debounceCts?.Cancel();
                _debounceCts?.Dispose();
                _debounceCts = new CancellationTokenSource();
                token = _debounceCts.Token;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(delay, token);
                    if (!token.IsCancellationRequested)
                    {
                        await action();
                    }
                }
                catch (OperationCanceledException) { }
            });
        }

        public void CancelDebounce()
        {
            lock (_debounceGate)
            {
                _debounceCts?.Cancel();
                _debounceCts?.Dispose();
                _debounceCts = null;
            }
        }

        public void StopWatcher()
        {
            if (Watcher != null)
            {
                try
                {
                    Watcher.EnableRaisingEvents = false;
                    Watcher.Dispose();
                }
                catch { }
                Watcher = null;
            }
        }

        public void Dispose()
        {
            CancelDebounce();
            StopWatcher();
            SyncLock.Dispose();
        }
    }
}
