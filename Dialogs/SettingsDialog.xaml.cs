using System.Windows;
using DriveMirror.Helpers;
using DriveMirror.Models;
using DriveMirror.Services;
using Microsoft.Win32;

namespace DriveMirror.Dialogs;

public partial class SettingsDialog : Window
{
    private readonly AppConfig _source;
    private readonly RcloneClient _rclone;

    public AppConfig? UpdatedConfig { get; private set; }

    public SettingsDialog(AppConfig current, RcloneClient rclone)
    {
        InitializeComponent();
        WindowHelper.EnableDarkTitleBar(this);

        _source = current;
        _rclone = rclone;

        PollSecondsTextBox.Text = current.PollIntervalSeconds.ToString();
        DebounceSecondsTextBox.Text = current.LocalDebounceSeconds.ToString();
        ConflictComboBox.SelectedIndex = (int)current.ConflictStrategy;
        ExcludesTextBox.Text = string.Join(Environment.NewLine, current.ExcludePatterns ?? []);
        StartWithWindowsCheckBox.IsChecked = current.StartWithWindows;
        MinimizeOnCloseCheckBox.IsChecked = current.MinimizeToTrayOnClose;
        AllowLargeDeletesCheckBox.IsChecked = current.AllowLargeDeletions;
        RclonePathTextBox.Text = current.RclonePath;
    }

    private void BrowseRclone_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Wskaż plik rclone.exe",
            Filter = "rclone.exe|rclone.exe|Pliki wykonywalne (*.exe)|*.exe"
        };

        if (dlg.ShowDialog(this) == true)
        {
            RclonePathTextBox.Text = dlg.FileName;
        }
    }

    private async void TestRclone_Click(object sender, RoutedEventArgs e)
    {
        var tester = new RcloneClient { RcloneExecutable = RclonePathTextBox.Text.Trim() };
        RcloneTestResultText.Text = "Sprawdzanie…";
        var (ok, text) = await tester.CheckVersionAsync();
        if (ok)
        {
            var remotes = await tester.ListRemotesAsync();
            RcloneTestResultText.Text = $"✔ {text} • Dyski: {(remotes.Count > 0 ? string.Join(", ", remotes) : "brak")}";
        }
        else
        {
            RcloneTestResultText.Text = $"✖ {text}";
        }
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(PollSecondsTextBox.Text.Trim(), out int pollSec) || pollSec < 15)
        {
            System.Windows.MessageBox.Show(this, "Interwał sprawdzania Google Drive musi być liczbą co najmniej 15 sekund.", "Nieprawidłowa wartość", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (!int.TryParse(DebounceSecondsTextBox.Text.Trim(), out int debounceSec) || debounceSec < 1 || debounceSec > 120)
        {
            System.Windows.MessageBox.Show(this, "Opóźnienie po zmianie lokalnej musi wynosić od 1 do 120 sekund.", "Nieprawidłowa wartość", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var excludes = ExcludesTextBox.Text
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Trim())
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        UpdatedConfig = new AppConfig
        {
            RclonePath = RclonePathTextBox.Text.Trim(),
            PollIntervalSeconds = pollSec,
            LocalDebounceSeconds = debounceSec,
            ConflictStrategy = ConflictComboBox.SelectedIndex switch
            {
                1 => ConflictStrategy.Path1Local,
                2 => ConflictStrategy.Path2Remote,
                _ => ConflictStrategy.Newer
            },
            ExcludePatterns = excludes,
            StartWithWindows = StartWithWindowsCheckBox.IsChecked == true,
            MinimizeToTrayOnClose = MinimizeOnCloseCheckBox.IsChecked == true,
            AllowLargeDeletions = AllowLargeDeletesCheckBox.IsChecked == true,
            Pairs = _source.Pairs
        };

        DialogResult = true;
    }
}
