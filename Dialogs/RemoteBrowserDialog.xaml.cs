using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using DriveMirror.Helpers;
using DriveMirror.Services;

namespace DriveMirror.Dialogs;

public partial class RemoteBrowserDialog : Window
{
    private readonly RcloneClient _rclone;
    private readonly string _remoteName;
    private string _currentPath;
    private CancellationTokenSource? _loadCts;

    public string SelectedPath { get; private set; } = string.Empty;

    public RemoteBrowserDialog(RcloneClient rclone, string remoteName, string initialPath)
    {
        InitializeComponent();
        WindowHelper.EnableDarkTitleBar(this);

        _rclone = rclone;
        _remoteName = remoteName.EndsWith(':') ? remoteName : remoteName + ":";
        _currentPath = (initialPath ?? string.Empty).Trim().Trim('/');

        Loaded += async (_, _) => await LoadCurrentFolderAsync();
    }

    private async Task LoadCurrentFolderAsync()
    {
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = new CancellationTokenSource();
        var ct = _loadCts.Token;

        CurrentPathText.Text = string.IsNullOrEmpty(_currentPath)
            ? $"{_remoteName}/"
            : $"{_remoteName}/{_currentPath}";
        UpButton.IsEnabled = !string.IsNullOrEmpty(_currentPath);
        SelectHighlightedButton.IsEnabled = false;
        FoldersListBox.ItemsSource = null;
        StatusText.Text = "Wczytywanie folderów z chmury…";
        SetBusy(true);

        var (ok, folders, error) = await _rclone.ListRemoteFoldersAsync(_remoteName, _currentPath, ct);
        if (ct.IsCancellationRequested) return;

        SetBusy(false);

        if (!ok)
        {
            StatusText.Text = $"Błąd odczytu: {error}";
            return;
        }

        FoldersListBox.ItemsSource = folders;
        StatusText.Text = folders.Count == 0
            ? "Brak podfolderów w tej lokalizacji."
            : $"Znaleziono folderów: {folders.Count}";
    }

    private void SetBusy(bool busy)
    {
        RefreshButton.IsEnabled = !busy;
        CreateFolderButton.IsEnabled = !busy;
    }

    private async void UpButton_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_currentPath)) return;

        int lastSlash = _currentPath.LastIndexOf('/');
        _currentPath = lastSlash > 0 ? _currentPath[..lastSlash] : string.Empty;
        await LoadCurrentFolderAsync();
    }

    private async void RefreshButton_Click(object sender, RoutedEventArgs e)
    {
        await LoadCurrentFolderAsync();
    }

    private async void FoldersListBox_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (FoldersListBox.SelectedItem is not string folderName) return;

        _currentPath = string.IsNullOrEmpty(_currentPath)
            ? folderName
            : $"{_currentPath}/{folderName}";
        await LoadCurrentFolderAsync();
    }

    private void FoldersListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        SelectHighlightedButton.IsEnabled = FoldersListBox.SelectedItem is string;
    }

    private async void CreateFolder_Click(object sender, RoutedEventArgs e)
    {
        var name = NewFolderTextBox.Text.Trim().Trim('/');
        if (string.IsNullOrWhiteSpace(name))
        {
            System.Windows.MessageBox.Show(this, "Wpisz nazwę nowego folderu w polu obok.", "Brak nazwy", MessageBoxButton.OK, MessageBoxImage.Information);
            NewFolderTextBox.Focus();
            return;
        }

        var fullPath = string.IsNullOrEmpty(_currentPath) ? name : $"{_currentPath}/{name}";
        SetBusy(true);
        StatusText.Text = $"Tworzenie folderu „{name}”…";

        var (ok, error) = await _rclone.CreateRemoteFolderAsync(_remoteName, fullPath);
        if (!ok)
        {
            SetBusy(false);
            StatusText.Text = $"Błąd tworzenia folderu: {error}";
            return;
        }

        NewFolderTextBox.Clear();
        await LoadCurrentFolderAsync();
        FoldersListBox.SelectedItem = name;
    }

    private void SelectCurrent_Click(object sender, RoutedEventArgs e)
    {
        SelectedPath = _currentPath;
        DialogResult = true;
    }

    private void SelectHighlighted_Click(object sender, RoutedEventArgs e)
    {
        if (FoldersListBox.SelectedItem is not string folderName) return;
        SelectedPath = string.IsNullOrEmpty(_currentPath) ? folderName : $"{_currentPath}/{folderName}";
        DialogResult = true;
    }
}
