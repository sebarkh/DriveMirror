using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text;
using DriveMirror.Models;

namespace DriveMirror.Services;

public enum SyncOutcomeKind
{
    Success,
    NeedsResync,
    NeedsForce,
    Error,
    Cancelled
}

public class SyncRunResult
{
    public SyncOutcomeKind Kind { get; init; }
    public string Summary { get; init; } = string.Empty;
    public string? ErrorDetail { get; init; }
    public int CopiedNew { get; init; }
    public int CopiedUpdated { get; init; }
    public int Deleted { get; init; }
    public List<string> RawLines { get; init; } = [];
}

public class RcloneClient
{
    private readonly ConcurrentDictionary<int, Process> _activeProcesses = new();

    public string RcloneExecutable { get; set; } = "rclone";

    public async Task<(bool Ok, string VersionText)> CheckVersionAsync(CancellationToken ct = default)
    {
        var (exit, stdout, stderr) = await RunCommandAsync(["version"], ct);
        if (exit == 0)
        {
            var firstLine = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? "rclone OK";
            return (true, firstLine);
        }
        return (false, string.IsNullOrWhiteSpace(stderr) ? "Nie znaleziono rclone" : stderr.Trim());
    }

    public async Task<List<string>> ListRemotesAsync(CancellationToken ct = default)
    {
        var (exit, stdout, _) = await RunCommandAsync(["listremotes"], ct);
        if (exit != 0) return [];

        var remotes = stdout
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(r => r.Trim())
            .Where(r => !string.IsNullOrWhiteSpace(r))
            .ToList();

        // Put gdrive: at the top if present
        remotes.Sort((a, b) =>
        {
            bool aG = a.Equals("gdrive:", StringComparison.OrdinalIgnoreCase);
            bool bG = b.Equals("gdrive:", StringComparison.OrdinalIgnoreCase);
            if (aG && !bG) return -1;
            if (!aG && bG) return 1;
            return string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
        });

        return remotes;
    }

    public async Task<(bool Ok, List<string> Folders, string? Error)> ListRemoteFoldersAsync(
        string remoteName,
        string subPath,
        CancellationToken ct = default)
    {
        var spec = BuildRemoteSpec(remoteName, subPath);
        var (exit, stdout, stderr) = await RunCommandAsync(["lsf", "--dirs-only", "--format", "p", spec], ct);

        if (exit != 0)
        {
            return (false, [], string.IsNullOrWhiteSpace(stderr) ? $"Błąd rclone (kod {exit})" : stderr.Trim());
        }

        var folders = stdout
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(f => f.Trim().TrimEnd('/'))
            .Where(f => !string.IsNullOrWhiteSpace(f))
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return (true, folders, null);
    }

    public async Task<(bool Ok, string? Error)> CreateRemoteFolderAsync(
        string remoteName,
        string fullSubPath,
        CancellationToken ct = default)
    {
        var spec = BuildRemoteSpec(remoteName, fullSubPath);
        var (exit, _, stderr) = await RunCommandAsync(["mkdir", spec], ct);
        return exit == 0
            ? (true, null)
            : (false, string.IsNullOrWhiteSpace(stderr) ? $"Nie udało się utworzyć folderu (kod {exit})" : stderr.Trim());
    }

    public async Task<SyncRunResult> RunPairSyncAsync(
        SyncPairConfig pair,
        AppConfig appConfig,
        string workDir,
        bool forceResync,
        bool forceMaxDelete,
        CancellationToken ct)
    {
        if (!Directory.Exists(pair.LocalPath))
        {
            return new SyncRunResult
            {
                Kind = SyncOutcomeKind.Error,
                Summary = "Brak folderu lokalnego",
                ErrorDetail = $"Folder lokalny nie istnieje lub dysk jest odłączony: {pair.LocalPath}"
            };
        }

        // Ensure remote folder exists before syncing
        var remoteSpec = pair.FullRemoteSpec;
        if (!string.IsNullOrWhiteSpace(pair.RemotePath))
        {
            await RunCommandAsync(["mkdir", remoteSpec], ct);
        }

        if (pair.Mode == SyncMode.LocalToRemoteMirror)
        {
            return await RunOneWayMirrorAsync(pair, appConfig, ct);
        }

        return await RunBisyncWithSmartHandlingAsync(pair, appConfig, workDir, forceResync, forceMaxDelete, ct);
    }

    private async Task<SyncRunResult> RunOneWayMirrorAsync(
        SyncPairConfig pair,
        AppConfig appConfig,
        CancellationToken ct)
    {
        var args = new List<string>
        {
            "sync",
            pair.LocalPath,
            pair.FullRemoteSpec,
            "--create-empty-src-dirs",
            "--fast-list",
            "-v"
        };

        AppendExcludes(args, appConfig.ExcludePatterns);

        var (exit, stdout, stderr) = await RunCommandAsync(args, ct);
        if (ct.IsCancellationRequested)
        {
            return new SyncRunResult { Kind = SyncOutcomeKind.Cancelled, Summary = "Anulowano" };
        }

        var combined = CombineOutput(stdout, stderr);
        if (exit == 0)
        {
            return ParseSuccessResult(combined);
        }

        return new SyncRunResult
        {
            Kind = SyncOutcomeKind.Error,
            Summary = "Błąd synchronizacji lustrzanej",
            ErrorDetail = ExtractRelevantError(combined, exit),
            RawLines = combined
        };
    }

    private async Task<SyncRunResult> RunBisyncWithSmartHandlingAsync(
        SyncPairConfig pair,
        AppConfig appConfig,
        string workDir,
        bool forceResync,
        bool forceMaxDelete,
        CancellationToken ct)
    {
        Directory.CreateDirectory(workDir);

        bool hasExistingListings = Directory.EnumerateFiles(workDir, "*.lst").Any();
        bool doResync = forceResync || !hasExistingListings;

        var result = await ExecuteBisyncOnceAsync(pair, appConfig, workDir, doResync, forceMaxDelete, ct);

        // Special case: both folders were empty on the initial resync, so prior listing had 0 files.
        // Once the first file is added on either side, rclone reports "Empty prior Path1/Path2 listing".
        // In that exact scenario, automatically performing a safe --resync --resync-mode newer establishes the baseline.
        if (!doResync && result.Kind == SyncOutcomeKind.Error &&
            result.RawLines.Any(l =>
                l.Contains("Empty prior Path1 listing", StringComparison.OrdinalIgnoreCase) ||
                l.Contains("Empty prior Path2 listing", StringComparison.OrdinalIgnoreCase)))
        {
            result = await ExecuteBisyncOnceAsync(pair, appConfig, workDir, doResync: true, forceMaxDelete, ct);
        }

        return result;
    }

    private async Task<SyncRunResult> ExecuteBisyncOnceAsync(
        SyncPairConfig pair,
        AppConfig appConfig,
        string workDir,
        bool doResync,
        bool forceMaxDelete,
        CancellationToken ct)
    {
        var strategy = appConfig.ConflictStrategy switch
        {
            ConflictStrategy.Path1Local => "path1",
            ConflictStrategy.Path2Remote => "path2",
            _ => "newer"
        };

        var args = new List<string>
        {
            "bisync",
            pair.LocalPath,
            pair.FullRemoteSpec,
            "--workdir", workDir,
            "--create-empty-src-dirs",
            "--resilient",
            "--recover",
            "--max-lock", "5m",
            "--conflict-loser", "num",
            "-v"
        };

        if (doResync)
        {
            args.Add("--resync");
            args.Add("--resync-mode");
            args.Add(strategy);
        }
        else
        {
            args.Add("--conflict-resolve");
            args.Add(strategy);
        }

        if (forceMaxDelete || appConfig.AllowLargeDeletions)
        {
            args.Add("--force");
        }

        AppendExcludes(args, appConfig.ExcludePatterns);

        var (exit, stdout, stderr) = await RunCommandAsync(args, ct);
        if (ct.IsCancellationRequested)
        {
            return new SyncRunResult { Kind = SyncOutcomeKind.Cancelled, Summary = "Anulowano" };
        }

        var combined = CombineOutput(stdout, stderr);
        if (exit == 0)
        {
            return ParseSuccessResult(combined, wasResync: doResync);
        }

        var fullText = string.Join("\n", combined);

        if (fullText.Contains("Empty current Path1 listing", StringComparison.OrdinalIgnoreCase) ||
            fullText.Contains("Empty current Path2 listing", StringComparison.OrdinalIgnoreCase))
        {
            return new SyncRunResult
            {
                Kind = SyncOutcomeKind.NeedsResync,
                Summary = "Ochrona przed pustym folderem",
                ErrorDetail = "Jedna ze stron stała się całkowicie pusta. Aby uniknąć przypadkowej utraty wszystkich plików, rclone zatrzymał synchronizację. Kliknij 'Resync', jeśli to zamierzone.",
                RawLines = combined
            };
        }

        if (fullText.Contains("too many deletes", StringComparison.OrdinalIgnoreCase) ||
            fullText.Contains("Safety abort", StringComparison.OrdinalIgnoreCase) ||
            fullText.Contains("max-delete", StringComparison.OrdinalIgnoreCase))
        {
            return new SyncRunResult
            {
                Kind = SyncOutcomeKind.NeedsForce,
                Summary = "Wykryto usunięcie >50% plików",
                ErrorDetail = "Zabezpieczenie przed masowym usuwaniem zatrzymało synchronizację. Kliknij 'Wymuś sync', jeśli usunięcie plików było zamierzone.",
                RawLines = combined
            };
        }

        if (fullText.Contains("must run --resync", StringComparison.OrdinalIgnoreCase) ||
            fullText.Contains("cannot find prior", StringComparison.OrdinalIgnoreCase))
        {
            return new SyncRunResult
            {
                Kind = SyncOutcomeKind.NeedsResync,
                Summary = "Wymagana ponowna inicjalizacja (Resync)",
                ErrorDetail = ExtractRelevantError(combined, exit),
                RawLines = combined
            };
        }

        return new SyncRunResult
        {
            Kind = SyncOutcomeKind.Error,
            Summary = "Błąd synchronizacji",
            ErrorDetail = ExtractRelevantError(combined, exit),
            RawLines = combined
        };
    }

    private static void AppendExcludes(List<string> args, List<string> excludes)
    {
        foreach (var raw in excludes)
        {
            var pattern = raw?.Trim();
            if (!string.IsNullOrWhiteSpace(pattern))
            {
                args.Add("--exclude");
                args.Add(pattern);
            }
        }
    }

    private static SyncRunResult ParseSuccessResult(List<string> lines, bool wasResync = false)
    {
        int copiedNew = 0;
        int copiedUpdated = 0;
        int deleted = 0;

        foreach (var line in lines)
        {
            if (line.Contains("Copied (new)", StringComparison.OrdinalIgnoreCase))
                copiedNew++;
            else if (line.Contains("Copied (replaced existing)", StringComparison.OrdinalIgnoreCase) ||
                     line.Contains("Copied (server-side", StringComparison.OrdinalIgnoreCase))
                copiedUpdated++;
            else if (line.Contains(": Deleted", StringComparison.OrdinalIgnoreCase))
                deleted++;
        }

        var parts = new List<string>();
        if (copiedNew > 0) parts.Add($"+{copiedNew} nowych");
        if (copiedUpdated > 0) parts.Add($"↻{copiedUpdated} zaktualizowanych");
        if (deleted > 0) parts.Add($"−{deleted} usuniętych");

        string summary;
        if (parts.Count > 0)
        {
            summary = (wasResync ? "Resync: " : "Zsynchronizowano: ") + string.Join(", ", parts);
        }
        else
        {
            summary = wasResync ? "Inicjalizacja zakończona (brak zmian)" : "Wszystko aktualne (brak zmian)";
        }

        return new SyncRunResult
        {
            Kind = SyncOutcomeKind.Success,
            Summary = summary,
            CopiedNew = copiedNew,
            CopiedUpdated = copiedUpdated,
            Deleted = deleted,
            RawLines = lines
        };
    }

    private static string ExtractRelevantError(List<string> lines, int exitCode)
    {
        var errLine = lines.LastOrDefault(l =>
            l.Contains("ERROR", StringComparison.OrdinalIgnoreCase) ||
            l.Contains("CRITICAL", StringComparison.OrdinalIgnoreCase) ||
            l.Contains("Failed to", StringComparison.OrdinalIgnoreCase));

        if (!string.IsNullOrWhiteSpace(errLine))
        {
            var idx = errLine.IndexOf("ERROR", StringComparison.OrdinalIgnoreCase);
            return idx >= 0 ? errLine[idx..].Trim() : errLine.Trim();
        }

        return $"rclone zakończył pracę z kodem błędu {exitCode}.";
    }

    private static List<string> CombineOutput(string stdout, string stderr)
    {
        var list = new List<string>();
        if (!string.IsNullOrWhiteSpace(stdout))
            list.AddRange(stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries));
        if (!string.IsNullOrWhiteSpace(stderr))
            list.AddRange(stderr.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries));
        return list;
    }

    public static string BuildRemoteSpec(string remoteName, string subPath)
    {
        var r = (remoteName ?? "gdrive:").Trim();
        if (!r.EndsWith(':')) r += ":";
        var p = (subPath ?? string.Empty).Trim().TrimStart('/');
        return string.IsNullOrEmpty(p) ? r : $"{r}{p}";
    }

    private async Task<(int ExitCode, string StdOut, string StdErr)> RunCommandAsync(
        IEnumerable<string> arguments,
        CancellationToken ct)
    {
        var exe = string.IsNullOrWhiteSpace(RcloneExecutable) ? "rclone" : RcloneExecutable;
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        foreach (var arg in arguments)
        {
            psi.ArgumentList.Add(arg);
        }

        using var process = new Process { StartInfo = psi };
        try
        {
            if (!process.Start())
            {
                return (-1, string.Empty, $"Nie udało się uruchomić procesu: {exe}");
            }
        }
        catch (Exception ex)
        {
            return (-1, string.Empty, $"Nie można uruchomić rclone ({exe}): {ex.Message}");
        }

        _activeProcesses[process.Id] = process;
        try
        {
            var stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
            var stderrTask = process.StandardError.ReadToEndAsync(ct);

            await process.WaitForExitAsync(ct);
            var stdout = await stdoutTask;
            var stderr = await stderrTask;
            return (process.ExitCode, stdout, stderr);
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            return (-2, string.Empty, "Anulowano");
        }
        finally
        {
            _activeProcesses.TryRemove(process.Id, out _);
        }
    }

    public void KillAllActive()
    {
        foreach (var kv in _activeProcesses)
        {
            TryKill(kv.Value);
        }
        _activeProcesses.Clear();
    }

    private static void TryKill(Process p)
    {
        try
        {
            if (!p.HasExited) p.Kill(entireProcessTree: true);
        }
        catch { }
    }
}
