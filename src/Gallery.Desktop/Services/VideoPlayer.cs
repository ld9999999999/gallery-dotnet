using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Gallery.Core.Services;

namespace Gallery.Desktop.Services;

/// <summary>
/// Plays a video's picture, without sound, for the slideshow. ffmpeg decodes it at <see cref="Fps"/> frames a second,
/// turned and stretched as the item says and fitted inside a <see cref="Width"/> × <see cref="Height"/> frame with black
/// bars, and the frames are shown at their own pace. Pausing stops reading, which holds ffmpeg until play resumes.
/// </summary>
public sealed class VideoPlayer : IDisposable
{
    public const int Fps = 30;

    private readonly Ffmpeg _ffmpeg;
    private readonly string _path;
    private readonly int _rotation;
    private readonly double _squeeze;
    private readonly CancellationTokenSource _cts = new();
    private readonly WriteableBitmap[] _bitmaps = new WriteableBitmap[2];
    private readonly TaskCompletionSource<bool> _first = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Stopwatch _clock = new();
    private Process? _process;
    private volatile bool _paused;
    private int _shown;

    public VideoPlayer(Ffmpeg ffmpeg, string path, int rotation, double squeeze, int width, int height)
    {
        _ffmpeg = ffmpeg;
        _path = path;
        _rotation = ((rotation % 360) + 360) % 360;
        _squeeze = squeeze;
        Width = Math.Max(2, width / 2 * 2);
        Height = Math.Max(2, height / 2 * 2);
    }

    public int Width { get; }
    public int Height { get; }
    /// <summary>The frame on screen, a new bitmap each time (two are used in turn), on the UI thread.</summary>
    public event Action<Bitmap>? Frame;
    /// <summary>The video has played to its end (on the UI thread).</summary>
    public event Action? Ended;
    public int FramesShown { get; private set; }

    public bool IsPaused
    {
        get => _paused;
        set
        {
            if (_paused == value) return;
            _paused = value;
            if (value) _clock.Stop(); else _clock.Start();
        }
    }

    /// <summary>The ffmpeg filters: the item's quarter turns, its anamorphic stretch, the frame rate and the fit.</summary>
    internal string Filters()
    {
        var f = new List<string>();
        switch (_rotation)
        {
            case 90: f.Add("transpose=clock"); break;
            case 180: f.Add("hflip,vflip"); break;
            case 270: f.Add("transpose=cclock"); break;
        }
        if (_squeeze > 1)
        {
            var s = _squeeze.ToString("0.###", CultureInfo.InvariantCulture);
            f.Add($"scale='if(gte(iw,ih),iw*{s},iw)':'if(gte(iw,ih),ih,ih*{s})',setsar=1");
        }
        f.Add($"fps={Fps}");
        f.Add($"scale={Width}:{Height}:force_original_aspect_ratio=decrease");
        f.Add($"pad={Width}:{Height}:(ow-iw)/2:(oh-ih)/2:color=black");
        return string.Join(",", f);
    }

    /// <summary>Starts decoding. True once the first frame is on screen; false if none comes (no ffmpeg, a file it can't read).</summary>
    public Task<bool> StartAsync(TimeSpan timeout)
    {
        if (!_ffmpeg.IsAvailable) return Task.FromResult(false);
        try
        {
            _process = _ffmpeg.StartStreaming(["-i", _path, "-an", "-sn", "-vf", Filters(), "-f", "rawvideo", "-pix_fmt", "bgra", "pipe:1"]);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { return Task.FromResult(false); }
        if (!_paused) _clock.Start();
        _ = Task.Run(() => ReadAsync(_process.StandardOutput.BaseStream, _cts.Token));
        return WaitFirstAsync(timeout);
    }

    private async Task<bool> WaitFirstAsync(TimeSpan timeout)
    {
        var done = await Task.WhenAny(_first.Task, Task.Delay(timeout));
        return done == _first.Task && _first.Task.Result;
    }

    private async Task ReadAsync(Stream output, CancellationToken ct)
    {
        var size = Width * Height * 4;
        var frame = new byte[size];
        long n = 0;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (!await ReadFrameAsync(output, frame, ct)) break;
                if (n > 0) while (_paused) await Task.Delay(30, ct); // the first frame shows even while held
                var wait = n * 1000.0 / Fps - _clock.Elapsed.TotalMilliseconds;
                if (wait > 1) await Task.Delay(TimeSpan.FromMilliseconds(wait), ct);
                n++;
                await Dispatcher.UIThread.InvokeAsync(() => Show(frame));
                _first.TrySetResult(true);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException) { }
        _first.TrySetResult(false);
        if (n > 0 && !ct.IsCancellationRequested) Dispatcher.UIThread.Post(() => { if (!_cts.IsCancellationRequested) Ended?.Invoke(); });
    }

    private static async Task<bool> ReadFrameAsync(Stream s, byte[] buffer, CancellationToken ct)
    {
        var got = 0;
        while (got < buffer.Length)
        {
            var r = await s.ReadAsync(buffer.AsMemory(got), ct);
            if (r == 0) return false;
            got += r;
        }
        return true;
    }

    private void Show(byte[] frame)
    {
        if (_cts.IsCancellationRequested) return;
        var i = _shown++ % 2;
        var bmp = _bitmaps[i] ??= new WriteableBitmap(new PixelSize(Width, Height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
        using (var fb = bmp.Lock())
        {
            var row = Width * 4;
            if (fb.RowBytes == row) Marshal.Copy(frame, 0, fb.Address, frame.Length);
            else for (var y = 0; y < Height; y++) Marshal.Copy(frame, y * row, fb.Address + y * fb.RowBytes, row);
        }
        FramesShown++;
        Frame?.Invoke(bmp);
    }

    public void Dispose()
    {
        if (_cts.IsCancellationRequested) return;
        _cts.Cancel();
        try { if (_process is { HasExited: false }) _process.Kill(true); } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        _process?.Dispose();
        // The bitmaps may still be on screen until the slide's layer lets go of them; the garbage collector frees them.
    }
}
