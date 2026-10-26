using Dapper;
using Gallery.Core.Data;
using Gallery.Core.Models;

namespace Gallery.Core.Services;

/// <summary>What happened to one uploaded file. Status is "added", "duplicate" (the same file is already in the gallery) or "failed".</summary>
public sealed record UploadResult(string Status, string? Path = null, long? ItemId = null, string? Message = null);

/// <summary>
/// Saves uploaded photos, videos and audio in the upload folder (Admin → Settings) and adds them to the gallery
/// straight away, without a scan. The folder is outside the data directory, so uploads are ordinary library files: the
/// upload folder is added as a source, and with "year and month folders" on, each file goes in YYYY/MM by the date it
/// was taken (its metadata, then a date in its name, then the time the browser gives for the file).
/// </summary>
public sealed class UploadService
{
    private readonly SettingsService _settings;
    private readonly SourceService _sources;
    private readonly Scanner _scanner;
    private readonly MetadataService _meta;
    private readonly Db _db;
    private readonly ILogger<UploadService> _log;

    public UploadService(SettingsService settings, SourceService sources, Scanner scanner, MetadataService meta, Db db, ILogger<UploadService> log)
    {
        _settings = settings;
        _sources = sources;
        _scanner = scanner;
        _meta = meta;
        _db = db;
        _log = log;
    }

    /// <summary>The upload folder, or null when none is set (uploads are off).</summary>
    public string? Folder => _settings.Get(SettingsService.UploadDir) is { } v && !string.IsNullOrWhiteSpace(v) ? GalleryOptions.ExpandHome(v.Trim()) : null;

    public bool ByMonth => _settings.GetBool(SettingsService.UploadByMonth, true);

    /// <summary>Extensions an upload may have: everything the gallery indexes.</summary>
    public static IEnumerable<string> Extensions => FileTypes.Image.Concat(FileTypes.Raw).Concat(FileTypes.Video).Concat(FileTypes.Audio).Order();

    /// <summary>
    /// The files to upload from files and folders chosen on this computer (the desktop app). Folders are searched with
    /// their subfolders. Hidden files and files the gallery doesn't show (sidecars, documents) are left out and counted.
    /// </summary>
    public static (List<string> Files, int Skipped) FilesToUpload(IEnumerable<string> paths)
    {
        var files = new List<string>();
        var skipped = 0;
        var opts = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.Hidden | FileAttributes.System };
        void Consider(string file)
        {
            var name = Path.GetFileName(file);
            if (name.StartsWith('.') || FileTypes.Classify(Path.GetExtension(name)) is null) skipped++;
            else files.Add(file);
        }
        foreach (var path in paths)
        {
            if (Directory.Exists(path)) foreach (var f in Directory.EnumerateFiles(path, "*", opts).Order(StringComparer.Ordinal)) Consider(f);
            else if (File.Exists(path)) Consider(path);
        }
        return (files, skipped);
    }

    /// <summary>Why a folder can't hold uploads, or null when it can. It is created when it doesn't exist.</summary>
    public string? CheckFolder(string path)
    {
        var dir = GalleryOptions.ExpandHome(path.Trim()).TrimEnd('/');
        foreach (var (own, what) in new[] { (_settings.DataDir, "data directory"), (_settings.GetDerivedDir(), "derived content directory") })
        {
            var o = Path.GetFullPath(own).TrimEnd('/');
            if (dir == o || dir.StartsWith(o + "/", StringComparison.Ordinal))
                return $"The upload folder can't be inside the {what} ({o}): the gallery doesn't index files there.";
        }
        try { Directory.CreateDirectory(dir); }
        catch (Exception ex) { return $"Cannot create {dir}: {ex.Message}"; }
        // The folder can exist and still be closed to the gallery, e.g. owned by another user than the service runs as.
        var probe = Path.Combine(dir, $".gallery-write-test-{Guid.NewGuid():N}");
        try { File.WriteAllBytes(probe, []); File.Delete(probe); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"Gallery can't write to {dir} (it runs as the user \"{Environment.UserName}\"): {ex.Message}";
        }
        return null;
    }

    /// <summary>Makes sure the upload folder is indexed: inside an enabled source, or a source of its own.</summary>
    public void EnsureSource()
    {
        if (Folder is not { } dir) return;
        dir = dir.TrimEnd('/');
        var sources = _sources.All();
        bool Covers(SourceInfo s) { var p = GalleryOptions.ExpandHome(s.Path).TrimEnd('/'); return dir == p || dir.StartsWith(p + "/", StringComparison.Ordinal); }
        if (sources.Any(s => s.Enabled && Covers(s))) return;
        if (sources.FirstOrDefault(s => GalleryOptions.ExpandHome(s.Path).TrimEnd('/') == dir) is { } off)
            _sources.SetEnabled(off.Id, true);
        else if (_sources.Add(dir) is { } error)
            throw new IOException(error);
        _log.LogInformation("Added the upload folder {Dir} to the sources", dir);
    }

    /// <summary>
    /// Saves one file from <paramref name="body"/>. <paramref name="modified"/> is the file's time on the device it came
    /// from; it becomes the saved file's time, which dates files that carry no date of their own. <paramref name="length"/>
    /// (the request's Content-Length) is only used in log lines. Every failure is logged, so a problem shows on the server
    /// even when the browser only says that the connection was lost.
    /// </summary>
    public async Task<UploadResult> SaveAsync(string fileName, Stream body, DateTime? modified, CancellationToken ct, long? length = null)
    {
        var name = CleanName(fileName);
        UploadResult Fail(string message)
        {
            _log.LogWarning("Upload of {Name} failed: {Message}", name, message);
            return new("failed", Message: message);
        }
        if (Folder is not { } folder) return Fail("Uploads are off: choose an upload folder in Admin → Settings");
        var ext = Path.GetExtension(name);
        if (FileTypes.Classify(ext) is not { } cls) return Fail("Not a photo, video or audio file");
        if (CheckFolder(folder) is { } bad) return Fail(bad);
        try { EnsureSource(); }
        catch (IOException ex) { return Fail(ex.Message); }

        // Write under a dot name (the scanner skips those) with the real extension (metadata readers go by it).
        var temp = Path.Combine(folder, $".upload-{Guid.NewGuid():N}{ext.ToLowerInvariant()}");
        try
        {
            FileStream fs;
            try { fs = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20, FileOptions.Asynchronous); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Fail(ex.Message); }
            await using (fs)
            {
                try { await body.CopyToAsync(fs, 1 << 20, ct); }
                catch (Exception ex) when (ex is OperationCanceledException or IOException)
                {
                    _log.LogWarning("Upload of {Name} stopped after {Received:N0} of {Length} bytes: {Reason}", name, fs.Length,
                        length?.ToString("N0") ?? "?", ex is OperationCanceledException ? "the connection was closed" : ex.Message);
                    throw;
                }
            }
            if (modified is { } m && CaptureDate.IsPlausible(m, earliestYear: 1980)) File.SetLastWriteTime(temp, m);

            var size = new FileInfo(temp).Length;
            if (size == 0) return Fail("The file is empty");
            var hash = await Task.Run(() => Hasher.HashFile(temp), ct);
            using (var c = _db.Open())
                if (c.QueryFirstOrDefault<(long itemId, string path)?>("SELECT item_id, path FROM assets WHERE hash=@hash AND size=@size AND missing=0 LIMIT 1", new { hash, size }) is { } dup)
                {
                    _log.LogInformation("Upload {Name} is already in the gallery as {Path}", name, dup.path);
                    return new("duplicate", dup.path, dup.itemId, "Already in the gallery");
                }

            var dir = folder;
            if (ByMonth)
            {
                var meta = await _meta.ReadAsync(temp, cls.Kind, ct);
                var (taken, _) = Scanner.ChooseTakenAt(meta.TakenAt, name, new FileInfo(temp));
                var when = taken ?? modified ?? DateTime.Now;
                dir = Path.Combine(folder, when.ToString("yyyy"), when.ToString("MM"));
                Directory.CreateDirectory(dir);
            }
            var target = MoveToFreeName(temp, dir, name);
            _log.LogInformation("Uploaded {Name} ({Size:N0} bytes) to {Path}", name, size, target);

            var failed = await _scanner.IndexFilesAsync(new[] { target }, ct);
            using (var c = _db.Open())
            {
                var itemId = c.ExecuteScalar<long?>("SELECT item_id FROM assets WHERE path=@target", new { target });
                return failed > 0 || itemId is null
                    ? new("added", target, itemId, "Saved, but the file could not be read; it may not show in the gallery")
                    : new("added", target, itemId);
            }
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch (IOException) { }
        }
    }

    /// <summary>Moves the file in as "name.jpg", or "name.2.jpg" and so on when that is taken. A suffix like " (2)" or
    /// "-2" would group the file with the other one as a variation of the same photo (see <see cref="Scanner.NormalizeStem"/>).</summary>
    private static string MoveToFreeName(string temp, string dir, string name)
    {
        var stem = Path.GetFileNameWithoutExtension(name);
        var ext = Path.GetExtension(name);
        for (var n = 1; ; n++)
        {
            var target = Path.Combine(dir, n == 1 ? name : $"{stem}.{n}{ext}");
            if (File.Exists(target)) continue;
            try { File.Move(temp, target); return target; }
            catch (IOException) when (File.Exists(target)) { } // another upload took the name just now
        }
    }

    /// <summary>The file name without any folder, characters that aren't allowed in names, or leading dots (hidden files aren't indexed).</summary>
    internal static string CleanName(string fileName)
    {
        var name = Path.GetFileName(fileName.Replace('\\', '/'));
        var bad = Path.GetInvalidFileNameChars().Concat(new[] { ':', '*', '?', '"', '<', '>', '|' }).ToHashSet();
        name = new string(name.Where(ch => !char.IsControl(ch) && !bad.Contains(ch)).ToArray()).Trim();
        var ext = Path.GetExtension(name);
        var stem = Path.GetFileNameWithoutExtension(name).TrimStart('.').Trim();
        if (stem.Length == 0) stem = "upload";
        return (stem.Length > 200 ? stem[..200] : stem) + ext;
    }
}
