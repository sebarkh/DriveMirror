using System.IO;
using System.Windows;
using System.Windows.Controls;
using DriveMirror.Helpers;
using DriveMirror.Models;
using DriveMirror.Services;
using Microsoft.Win32;

namespace DriveMirror.Dialogs;

public partial class PairDialog : Window
{
    private readonly RcloneClient _rclone;
    private readonly SyncPairConfig? _existing;

    public SyncPairConfig? ResultPair { get; private set; }

    public PairDialog(RcloneClient rclone, SyncPairConfig? existing)
    {
        InitializeComponent();
        WindowHelper.EnableDarkTitleBar(this);

        _rclone = rclone;
        _existing = existing;

        if (existing != null)
        {
            HeaderTitle.Text = "Edytuj parę folderów";
            NameTextBox.Text = existing.Name;
            LocalPathTextBox.Text = existing.LocalPath;
            RemotePathTextBox.Text = existing.RemotePath;
            ModeComboBox.SelectedIndex = existing.Mode == SyncMode.LocalToRemoteMirror ? 1 : 0;
            SelectIntervalItem(existing.PollIntervalOverrideSeconds ?? 0);
        }
        else
        {
            ModeComboBox.SelectedIndex = 0;
            IntervalComboBox.SelectedIndex = 0;
        }

        Loaded += async (_, _) => await LoadRemotesAsync();
    }

    private async Task LoadRemotesAsync()
    {
        var remotes = await _rclone.ListRemotesAsync();
        if (remotes.Count == 0)
        {
            remotes.Add("gdrive:");
        }

        RemoteComboBox.ItemsSource = remotes;

        var preferred = _existing?.RemoteName;
        if (!string.IsNullOrWhiteSpace(preferred))
        {
            var match = remotes.FirstOrDefault(r => r.Equals(preferred, StringComparison.OrdinalIgnoreCase));
            if (match != null)
                RemoteComboBox.SelectedItem = match;
            else
                RemoteComboBox.Text = preferred;
        }
        else
        {
            RemoteComboBox.SelectedIndex = 0;
        }
    }

    private void SelectIntervalItem(int seconds)
    {
        for (int i = 0; i < IntervalComboBox.Items.Count; i++)
        {
            if (IntervalComboBox.Items[i] is ComboBoxItem item &&
                int.TryParse(item.Tag?.ToString(), out int val) &&
                val == seconds)
            {
                IntervalComboBox.SelectedIndex = i;
                return;
            }
        }
        IntervalComboBox.SelectedIndex = 0;
    }

    private void BrowseLocal_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = "Wybierz folder lokalny do synchronizacji",
            Multiselect = false
        };

        if (!string.IsNullOrWhiteSpace(LocalPathTextBox.Text) && Directory.Exists(LocalPathTextBox.Text))
        {
            dlg.InitialDirectory = LocalPathTextBox.Text;
        }

        if (dlg.ShowDialog(this) == true)
        {
            LocalPathTextBox.Text = dlg.FolderName;
            if (string.IsNullOrWhiteSpace(NameTextBox.Text))
            {
                NameTextBox.Text = Path.GetFileName(dlg.FolderName.TrimEnd('\\', '/'));
            }
        }
    }

    private void BrowseRemote_Click(object sender, RoutedEventArgs e)
    {
        var remote = (RemoteComboBox.Text ?? "gdrive:").Trim();
        if (string.IsNullOrWhiteSpace(remote)) remote = "gdrive:";
        if (!remote.EndsWith(':')) remote += ":";

        var browser = new RemoteBrowserDialog(_rclone, remote, RemotePathTextBox.Text.Trim())
        {
            Owner = this
        };

        if (browser.ShowDialog() == true)
        {
            RemotePathTextBox.Text = browser.SelectedPath;
            if (string.IsNullOrWhiteSpace(NameTextBox.Text) && !string.IsNullOrWhiteSpace(browser.SelectedPath))
            {
                NameTextBox.Text = browser.SelectedPath.Split('/').LastOrDefault() ?? string.Empty;
            }
        }
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var localPath = LocalPathTextBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(localPath))
        {
            System.Windows.MessageBox.Show(this, "Wybierz folder na komputerze.", "Brak folderu", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (!Directory.Exists(localPath))
        {
            var create = System.Windows.MessageBox.Show(
                this,
                $"Folder lokalny nie istnieje:\n{localPath}\n\nCzy chcesz go teraz utworzyć?",
                "Utworzyć folder?",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            if (create == MessageBoxResult.Yes)
            {
                try
                {
                    Directory.CreateDirectory(localPath);
                }
                catch (Exception ex)
                {
                    System.Windows.MessageBox.Show(this, $"Nie udało się utworzyć folderu: {ex.Message}", "Błąd", MessageBoxButton.OK, MessageBoxImage.Error);
                    return;
                }
            }
            else
            {
                return;
            }
        }

        var remoteName = (RemoteComboBox.Text ?? "gdrive:").Trim();
        if (string.IsNullOrWhiteSpace(remoteName))
        {
            System.Windows.MessageBox.Show(this, "Wybierz dysk zdalny (np. gdrive:).", "Brak dysku zdalnego", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (!remoteName.EndsWith(':')) remoteName += ":";

        var remotePath = RemotePathTextBox.Text.Trim().Trim('/');
        if (string.IsNullOrWhiteSpace(remotePath))
        {
            var confirmRoot = System.Windows.MessageBox.Show(
                this,
                $"Nie podano podfolderu na {remoteName} — wybrano GŁÓWNY katalog całego dysku w chmurze.\n\nCzy na pewno chcesz synchronizować cały główny katalog Google Drive?",
                "Uwaga — główny katalog",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);

            if (confirmRoot != MessageBoxResult.Yes) return;
        }

        var mode = ModeComboBox.SelectedIndex == 1 ? SyncMode.LocalToRemoteMirror : SyncMode.TwoWay;
        int? intervalOverride = null;
        if (IntervalComboBox.SelectedItem is ComboBoxItem intervalItem &&
            int.TryParse(intervalItem.Tag?.ToString(), out int secs) &&
            secs > 0)
        {
            intervalOverride = secs;
        }

        var displayName = NameTextBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(displayName))
        {
            displayName = Path.GetFileName(localPath.TrimEnd('\\', '/'));
        }

        ResultPair = new SyncPairConfig
        {
            Id = _existing?.Id ?? Guid.NewGuid().ToString("N")[..12],
            Name = displayName,
            LocalPath = localPath,
            RemoteName = remoteName,
            RemotePath = remotePath,
            Mode = mode,
            PollIntervalOverrideSeconds = intervalOverride,
            Enabled = _existing?.Enabled ?? true
        };

        DialogResult = true;
    }
}
