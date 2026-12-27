using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace DriveMirror.Services;

public sealed class TrayManager : IDisposable
{
    private readonly NotifyIcon _notifyIcon;
    private readonly ToolStripMenuItem _pauseMenuItem;
    private readonly Icon _idleIcon;
    private readonly Icon _syncingIcon;
    private readonly Icon _pausedIcon;
    private readonly Icon _errorIcon;
    private bool _balloonShownOnce;
    private bool _disposed;

    public event Action? ShowWindowRequested;
    public event Action? SyncAllRequested;
    public event Action? TogglePauseRequested;
    public event Action? ExitRequested;

    public TrayManager()
    {
        _idleIcon = CreateStatusIcon(Color.FromArgb(34, 197, 94), Color.FromArgb(20, 83, 45));
        _syncingIcon = CreateStatusIcon(Color.FromArgb(59, 130, 246), Color.FromArgb(30, 58, 138));
        _pausedIcon = CreateStatusIcon(Color.FromArgb(148, 163, 184), Color.FromArgb(51, 65, 85));
        _errorIcon = CreateStatusIcon(Color.FromArgb(239, 68, 68), Color.FromArgb(127, 29, 29));

        var menu = new ContextMenuStrip();
        var openItem = new ToolStripMenuItem("Otwórz DriveMirror");
        openItem.Font = new Font(openItem.Font, FontStyle.Bold);
        openItem.Click += (_, _) => ShowWindowRequested?.Invoke();

        var syncNowItem = new ToolStripMenuItem("Synchronizuj wszystko teraz");
        syncNowItem.Click += (_, _) => SyncAllRequested?.Invoke();

        _pauseMenuItem = new ToolStripMenuItem("Wstrzymaj synchronizację");
        _pauseMenuItem.Click += (_, _) => TogglePauseRequested?.Invoke();

        var exitItem = new ToolStripMenuItem("Zamknij całkowicie");
        exitItem.Click += (_, _) => ExitRequested?.Invoke();

        menu.Items.Add(openItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(syncNowItem);
        menu.Items.Add(_pauseMenuItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(exitItem);

        _notifyIcon = new NotifyIcon
        {
            Icon = _idleIcon,
            Text = "DriveMirror — gotowy",
            ContextMenuStrip = menu,
            Visible = true
        };

        _notifyIcon.DoubleClick += (_, _) => ShowWindowRequested?.Invoke();
    }

    public void UpdateStatus(GlobalEngineStatus status, int activePairsCount)
    {
        if (_disposed) return;

        _notifyIcon.Icon = status switch
        {
            GlobalEngineStatus.Syncing => _syncingIcon,
            GlobalEngineStatus.Paused => _pausedIcon,
            GlobalEngineStatus.HasErrors => _errorIcon,
            _ => _idleIcon
        };

        var statusLabel = status switch
        {
            GlobalEngineStatus.Syncing => "Synchronizacja w toku…",
            GlobalEngineStatus.Paused => "Wstrzymano",
            GlobalEngineStatus.HasErrors => "Wymaga uwagi (błąd/resync)",
            _ => $"Aktywny ({activePairsCount} par)"
        };

        var tooltip = $"DriveMirror — {statusLabel}";
        _notifyIcon.Text = tooltip.Length > 63 ? tooltip[..63] : tooltip;
        _pauseMenuItem.Text = status == GlobalEngineStatus.Paused
            ? "Wznów synchronizację"
            : "Wstrzymaj synchronizację";
    }

    public void ShowMinimizedHintOnce()
    {
        if (_disposed || _balloonShownOnce) return;
        _balloonShownOnce = true;
        _notifyIcon.ShowBalloonTip(
            2500,
            "DriveMirror działa w tle",
            "Aplikacja nadal monitoruje wybrane foldery w zasobniku systemowym.",
            ToolTipIcon.Info);
    }

    private static Icon CreateStatusIcon(Color accent, Color darkBg)
    {
        using var bmp = new Bitmap(32, 32);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);

        using (var bgBrush = new SolidBrush(darkBg))
        using (var borderPen = new Pen(accent, 2.5f))
        {
            g.FillEllipse(bgBrush, 2, 2, 28, 28);
            g.DrawEllipse(borderPen, 2, 2, 28, 28);
        }

        // Draw crisp two-way sync arrows inside
        using var arrowPen = new Pen(Color.White, 2.2f)
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
            LineJoin = LineJoin.Round
        };

        // Top arrow (left -> right)
        g.DrawLine(arrowPen, 9, 12, 22, 12);
        g.DrawLine(arrowPen, 18, 8, 22, 12);
        g.DrawLine(arrowPen, 18, 16, 22, 12);

        // Bottom arrow (right -> left)
        g.DrawLine(arrowPen, 23, 20, 10, 20);
        g.DrawLine(arrowPen, 14, 16, 10, 20);
        g.DrawLine(arrowPen, 14, 24, 10, 20);

        IntPtr hIcon = bmp.GetHicon();
        return Icon.FromHandle(hIcon);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _idleIcon.Dispose();
        _syncingIcon.Dispose();
        _pausedIcon.Dispose();
        _errorIcon.Dispose();
    }
}
