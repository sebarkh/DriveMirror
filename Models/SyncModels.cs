using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace DriveMirror.Models;

public enum SyncMode
{
    TwoWay = 0,
    LocalToRemoteMirror = 1
}

public enum ConflictStrategy
{
    Newer = 0,
    Path1Local = 1,
    Path2Remote = 2
}

public enum PairSyncState
{
    Idle,
    Synced,
    PendingLocal,
    Syncing,
    Paused,
    NeedsResync,
    NeedsForce,
    Error
}

public class AppConfig
{
    public string RclonePath { get; set; } = string.Empty;
    public int PollIntervalSeconds { get; set; } = 60;
    public int LocalDebounceSeconds { get; set; } = 4;
    public ConflictStrategy ConflictStrategy { get; set; } = ConflictStrategy.Newer;
    public bool AllowLargeDeletions { get; set; } = false;
    public bool StartWithWindows { get; set; } = false;
    public bool MinimizeToTrayOnClose { get; set; } = true;
    public List<string> ExcludePatterns { get; set; } =
    [
        "desktop.ini",
        "Thumbs.db",
        "~$*",
        "*.tmp",
        "*.part",
        "*.crdownload",
        ".DS_Store"
    ];
    public List<SyncPairConfig> Pairs { get; set; } = [];
}

public class SyncPairConfig
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string Name { get; set; } = string.Empty;
    public string LocalPath { get; set; } = string.Empty;
    public string RemoteName { get; set; } = "gdrive:";
    public string RemotePath { get; set; } = string.Empty;
    public SyncMode Mode { get; set; } = SyncMode.TwoWay;
    public int? PollIntervalOverrideSeconds { get; set; }
    public bool Enabled { get; set; } = true;

    [JsonIgnore]
    public string FullRemoteSpec
    {
        get
        {
            var remote = (RemoteName ?? "gdrive:").Trim();
            if (!remote.EndsWith(':')) remote += ":";
            var path = (RemotePath ?? string.Empty).Trim().TrimStart('/');
            return string.IsNullOrEmpty(path) ? remote : $"{remote}{path}";
        }
    }
}

public class SyncPairViewModel : INotifyPropertyChanged
{
    public SyncPairConfig Config { get; }

    private PairSyncState _state = PairSyncState.Idle;
    private string _statusText = "Oczekuje";
    private string _lastSummary = "Jeszcze nie synchronizowano";
    private DateTime? _lastSyncedAt;
    private string? _lastError;

    public SyncPairViewModel(SyncPairConfig config)
    {
        Config = config;
        if (!config.Enabled)
        {
            _state = PairSyncState.Paused;
            _statusText = "Wstrzymano";
        }
    }

    public string Id => Config.Id;

    public string DisplayName =>
        string.IsNullOrWhiteSpace(Config.Name)
            ? System.IO.Path.GetFileName(Config.LocalPath.TrimEnd('\\', '/')) is { Length: > 0 } folder
                ? folder
                : Config.LocalPath
            : Config.Name;

    public string LocalPath => Config.LocalPath;
    public string FullRemoteSpec => Config.FullRemoteSpec;
    public bool Enabled => Config.Enabled;

    public string ModeLabel => Config.Mode == SyncMode.TwoWay
        ? "⇄ Dwukierunkowa"
        : "→ Lustro (PC → Drive)";

    public string DirectionArrow => Config.Mode == SyncMode.TwoWay ? "⇄" : "→";

    public string IntervalLabel => Config.PollIntervalOverrideSeconds is > 0
        ? $"Co {FormatSeconds(Config.PollIntervalOverrideSeconds.Value)}"
        : "Interwał domyślny";

    public PairSyncState State
    {
        get => _state;
        set
        {
            if (_state != value)
            {
                _state = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(StateBadgeBackground));
                OnPropertyChanged(nameof(StateBadgeForeground));
                OnPropertyChanged(nameof(IsSyncing));
                OnPropertyChanged(nameof(CanSyncNow));
                OnPropertyChanged(nameof(ShowResyncButton));
                OnPropertyChanged(nameof(ShowForceButton));
                OnPropertyChanged(nameof(PauseButtonText));
            }
        }
    }

    public string StatusText
    {
        get => _statusText;
        set { if (_statusText != value) { _statusText = value; OnPropertyChanged(); } }
    }

    public string LastSummary
    {
        get => _lastSummary;
        set { if (_lastSummary != value) { _lastSummary = value; OnPropertyChanged(); } }
    }

    public DateTime? LastSyncedAt
    {
        get => _lastSyncedAt;
        set
        {
            if (_lastSyncedAt != value)
            {
                _lastSyncedAt = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(LastSyncedLabel));
            }
        }
    }

    public string LastSyncedLabel => _lastSyncedAt.HasValue
        ? $"Ostatnio: {_lastSyncedAt.Value:HH:mm:ss}"
        : "Nie synchronizowano";

    public string? LastError
    {
        get => _lastError;
        set
        {
            if (_lastError != value)
            {
                _lastError = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(HasError));
            }
        }
    }

    public bool HasError => !string.IsNullOrWhiteSpace(_lastError);
    public bool IsSyncing => State == PairSyncState.Syncing;
    public bool CanSyncNow => State != PairSyncState.Syncing;
    public bool ShowResyncButton => State == PairSyncState.NeedsResync;
    public bool ShowForceButton => State == PairSyncState.NeedsForce;
    public string PauseButtonText => Config.Enabled ? "⏸ Wstrzymaj" : "▶ Wznów";

    public string StateBadgeBackground => State switch
    {
        PairSyncState.Synced => "#163A2B",
        PairSyncState.Syncing => "#173452",
        PairSyncState.PendingLocal => "#3D3114",
        PairSyncState.Paused => "#2A2E37",
        PairSyncState.NeedsResync or PairSyncState.NeedsForce => "#452A12",
        PairSyncState.Error => "#4A1B20",
        _ => "#252932"
    };

    public string StateBadgeForeground => State switch
    {
        PairSyncState.Synced => "#4ADE80",
        PairSyncState.Syncing => "#60A5FA",
        PairSyncState.PendingLocal => "#FBBF24",
        PairSyncState.Paused => "#9CA3AF",
        PairSyncState.NeedsResync or PairSyncState.NeedsForce => "#FB923C",
        PairSyncState.Error => "#F87171",
        _ => "#CBD5E1"
    };

    public void RefreshConfigBindings()
    {
        OnPropertyChanged(nameof(DisplayName));
        OnPropertyChanged(nameof(LocalPath));
        OnPropertyChanged(nameof(FullRemoteSpec));
        OnPropertyChanged(nameof(Enabled));
        OnPropertyChanged(nameof(ModeLabel));
        OnPropertyChanged(nameof(DirectionArrow));
        OnPropertyChanged(nameof(IntervalLabel));
        OnPropertyChanged(nameof(PauseButtonText));
    }

    private static string FormatSeconds(int seconds)
    {
        if (seconds < 60) return $"{seconds} s";
        if (seconds % 60 == 0) return $"{seconds / 60} min";
        return $"{seconds / 60} min {seconds % 60} s";
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public class LogEntry
{
    public DateTime Timestamp { get; init; } = DateTime.Now;
    public string Level { get; init; } = "INFO";
    public string PairName { get; init; } = "System";
    public string Message { get; init; } = string.Empty;

    public string TimeFormatted => Timestamp.ToString("HH:mm:ss");

    public string LevelColor => Level switch
    {
        "OK" => "#4ADE80",
        "WARN" => "#FBBF24",
        "ERR" => "#F87171",
        "SYNC" => "#60A5FA",
        _ => "#94A3B8"
    };
}
