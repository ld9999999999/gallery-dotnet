using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Gallery.Core.Services;

namespace Gallery.Desktop.ViewModels;

/// <summary>
/// Uploading, as in the web gallery: files and folders chosen with Upload… or dropped on the window are copied into the
/// upload folder (Settings → Uploads) and added to the library at once. One file at a time; files added while an
/// upload runs join it. The status bar shows the progress and then what happened.
/// </summary>
public sealed partial class MainViewModel
{
    private readonly Queue<string> _uploadQueue = new();
    private CancellationTokenSource? _uploadCts;
    private int _uploadTotal, _uploadDone, _uploadAdded, _uploadDuplicates, _uploadSkipped;
    private readonly List<string> _uploadFailures = new();

    [ObservableProperty] private string _uploadText = "";
    /// <summary>The files that failed, one per line, for the status bar's tooltip.</summary>
    [ObservableProperty] private string? _uploadDetails;
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(StopUploadCommand))] private bool _isUploading;

    [RelayCommand]
    private async Task UploadFilesAsync()
    {
        if (Shell is not { } shell) return;
        var files = await shell.PickFilesAsync("Upload photos, videos or audio", UploadService.Extensions);
        await UploadAsync(files);
    }

    [RelayCommand]
    private async Task UploadFolderAsync()
    {
        if (Shell is not { } shell) return;
        if (await shell.PickFolderAsync("Upload a folder of photos, videos or audio", null) is { } folder) await UploadAsync(new[] { folder });
    }

    [RelayCommand(CanExecute = nameof(IsUploading))]
    private void StopUpload() => _uploadCts?.Cancel();

    /// <summary>
    /// Uploads files and the media files in folders. Without an upload folder, asks for one first. Returns when the
    /// upload is done, or at once if one is already running (the files join it).
    /// </summary>
    public async Task UploadAsync(IReadOnlyCollection<string> paths)
    {
        if (Library is not { } lib || paths.Count == 0) return;
        if (lib.Uploads.Folder is null && !await ChooseUploadFolderAsync()) return;
        var (files, skipped) = await Task.Run(() => UploadService.FilesToUpload(paths));
        if (!IsUploading) { _uploadTotal = _uploadDone = _uploadAdded = _uploadDuplicates = _uploadSkipped = 0; _uploadFailures.Clear(); }
        _uploadSkipped += skipped;
        _uploadTotal += files.Count;
        foreach (var f in files) _uploadQueue.Enqueue(f);
        if (IsUploading) { ShowUploadProgress(null); return; }

        IsUploading = true;
        using var cts = _uploadCts = new CancellationTokenSource();
        try
        {
            while (lib == Library && _uploadQueue.TryDequeue(out var path))
            {
                ShowUploadProgress(path);
                UploadResult r;
                try
                {
                    r = await Task.Run(async () =>
                    {
                        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.Asynchronous | FileOptions.SequentialScan);
                        return await lib.Uploads.SaveAsync(Path.GetFileName(path), stream, File.GetLastWriteTime(path), cts.Token);
                    });
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { r = new("failed", Message: ex.Message); }
                _uploadDone++;
                switch (r.Status)
                {
                    case "added": _uploadAdded++; break;
                    case "duplicate": _uploadDuplicates++; break;
                    default: _uploadFailures.Add($"{Path.GetFileName(path)}: {r.Message}"); break;
                }
            }
        }
        finally
        {
            _uploadQueue.Clear();
            _uploadCts = null;
            IsUploading = false;
            ShowUploadResult(stopped: cts.IsCancellationRequested ? _uploadTotal - _uploadDone : 0);
        }
        if (lib == Library) await RefreshAllAsync();
    }

    /// <summary>Asks for the upload folder and saves it. Returns false when cancelled or the folder can't be used.</summary>
    private async Task<bool> ChooseUploadFolderAsync()
    {
        if (Shell is not { } shell) return false;
        var choice = await shell.ChooseAsync("Choose an upload folder",
            "Uploads are copied into a folder of their own, which becomes one of the source folders. It can't be inside the library folder.",
            new[] { "Choose a folder…", "Cancel" });
        if (choice != 0 || await shell.PickFolderAsync("Choose the folder for uploads", null) is not { } folder) return false;
        if (await SettingsPage.SaveUploadFolderAsync(folder) is not { } error) return true;
        await shell.ChooseAsync("Can't use that folder", error, new[] { "OK" });
        return false;
    }

    private void ShowUploadProgress(string? current)
    {
        var name = current is null ? "" : $" · {Path.GetFileName(current)}";
        UploadText = $"Uploading {Math.Min(_uploadDone + 1, _uploadTotal):N0} of {_uploadTotal:N0}{name}";
        UploadDetails = null;
    }

    private void ShowUploadResult(int stopped)
    {
        var parts = new List<string> { $"{_uploadAdded:N0} added" };
        if (_uploadDuplicates > 0) parts.Add($"{_uploadDuplicates:N0} already in the gallery");
        if (_uploadFailures.Count > 0) parts.Add($"{_uploadFailures.Count:N0} failed");
        if (stopped > 0) parts.Add($"{stopped:N0} not uploaded");
        if (_uploadSkipped > 0) parts.Add($"{_uploadSkipped:N0} skipped (not photos, videos or audio)");
        UploadText = (stopped > 0 ? "Upload stopped: " : "Upload finished: ") + string.Join(" · ", parts);
        UploadDetails = _uploadFailures.Count > 0 ? string.Join("\n", _uploadFailures.Take(20)) + (_uploadFailures.Count > 20 ? $"\n… and {_uploadFailures.Count - 20:N0} more" : "") : null;
    }
}
