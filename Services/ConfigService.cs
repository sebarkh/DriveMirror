using System.IO;
using System.Text.Json;
using DriveMirror.Models;
using Microsoft.Win32;

namespace DriveMirror.Services;

public class ConfigService
{
    private const string StartupRegistryPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string StartupValueName = "DriveMirror";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public string AppDataDir { get; }
    public string ConfigPath { get; }
    public string BisyncRootDir { get; }

    public ConfigService()
    {
        AppDataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DriveMirror");
        ConfigPath = Path.Combine(AppDataDir, "config.json");
        BisyncRootDir = Path.Combine(AppDataDir, "bisync");

        Directory.CreateDirectory(AppDataDir);
        Directory.CreateDirectory(BisyncRootDir);
    }

    public AppConfig Load()
    {
        AppConfig config;
        if (File.Exists(ConfigPath))
        {
            try
            {
                var json = File.ReadAllText(ConfigPath);
                config = JsonSerializer.Deserialize<AppConfig>(json, JsonOptions) ?? new AppConfig();
            }
            catch
            {
                config = new AppConfig();
            }
        }
        else
        {
            config = new AppConfig();
        }

        if (string.IsNullOrWhiteSpace(config.RclonePath) || !File.Exists(config.RclonePath))
        {
            config.RclonePath = DetectRclonePath() ?? string.Empty;
        }

        if (config.PollIntervalSeconds < 15) config.PollIntervalSeconds = 60;
        if (config.LocalDebounceSeconds < 1) config.LocalDebounceSeconds = 4;
        config.ExcludePatterns ??= [];
        config.Pairs ??= [];

        config.StartWithWindows = IsStartupEnabled();
        return config;
    }

    public void Save(AppConfig config)
    {
        Directory.CreateDirectory(AppDataDir);
        var json = JsonSerializer.Serialize(config, JsonOptions);
        File.WriteAllText(ConfigPath, json);
        ApplyStartupSetting(config.StartWithWindows);
    }

    public string GetPairWorkDir(string pairId)
    {
        var dir = Path.Combine(BisyncRootDir, pairId);
        Directory.CreateDirectory(dir);
        return dir;
    }

    public void DeletePairWorkDir(string pairId)
    {
        try
        {
            var dir = Path.Combine(BisyncRootDir, pairId);
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup
        }
    }

    public static string? DetectRclonePath()
    {
        // 1. Check PATH
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(dir.Trim(), "rclone.exe");
                if (File.Exists(candidate)) return candidate;
            }
            catch { }
        }

        // 2. Check WinGet packages folder
        try
        {
            var wingetDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Microsoft", "WinGet", "Packages");
            if (Directory.Exists(wingetDir))
            {
                foreach (var pkg in Directory.EnumerateDirectories(wingetDir, "Rclone.Rclone*"))
                {
                    var found = Directory.EnumerateFiles(pkg, "rclone.exe", SearchOption.AllDirectories).FirstOrDefault();
                    if (found != null) return found;
                }
            }
        }
        catch { }

        // 3. Common install locations
        string[] fallbacks =
        [
            @"C:\Program Files\rclone\rclone.exe",
            @"C:\rclone\rclone.exe",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "scoop", "shims", "rclone.exe")
        ];

        foreach (var path in fallbacks)
        {
            if (File.Exists(path)) return path;
        }

        return null;
    }

    public static bool IsStartupEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(StartupRegistryPath, writable: false);
            var val = key?.GetValue(StartupValueName) as string;
            return !string.IsNullOrWhiteSpace(val);
        }
        catch
        {
            return false;
        }
    }

    public static void ApplyStartupSetting(bool enable)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(StartupRegistryPath, writable: true);
            if (key == null) return;

            if (enable)
            {
                var exePath = Environment.ProcessPath;
                if (!string.IsNullOrWhiteSpace(exePath))
                {
                    key.SetValue(StartupValueName, $"\"{exePath}\" --minimized");
                }
            }
            else
            {
                key.DeleteValue(StartupValueName, throwOnMissingValue: false);
            }
        }
        catch
        {
            // Ignore registry permission issues
        }
    }
}
