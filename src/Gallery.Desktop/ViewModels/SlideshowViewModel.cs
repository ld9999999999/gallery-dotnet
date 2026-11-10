using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Gallery.Core.Models;
using Gallery.Core.Services;
using Gallery.Desktop.Services;

namespace Gallery.Desktop.ViewModels;

/// <summary>One picture in the slideshow: a photo's preview, or a video playing (its frames replace <see cref="Image"/>).</summary>
public sealed partial class Slide : ObservableObject, IDisposable
{
    public Slide(int index, ItemDto item, Bitmap? image, VideoPlayer? video)
    {
        Index = index;
        Item = item;
        _image = image;
        Video = video;
        if (video is not null) video.Frame += f => Image = f;
    }

    public int Index { get; }
    public ItemDto Item { get; }
    public VideoPlayer? Video { get; }
    [ObservableProperty] private Bitmap? _image;

    public void Dispose()
    {
        if (Video is { } v) v.Dispose();
        else Image?.Dispose();
    }
}

/// <summary>
/// The slideshow, over a grid: its photos and videos one after another, as in the web gallery. A photo stays on screen
/// for <see cref="SlideshowOptions.Seconds"/> once it has come in, and a video plays (without sound) to its end or for
/// the same time. Audio is left out, and after the last item it starts over. The next slide is made ready while one is
/// on screen. The view draws the transitions (<see cref="Shown"/>); this waits for them to finish.
/// </summary>
public sealed partial class SlideshowViewModel : ViewModelBase, IDisposable
{
    public const int FadeMs = 1000, FlyMs = 1100, FirstMs = 500;
    private static readonly TimeSpan LoadTimeout = TimeSpan.FromSeconds(15);
    private const int ControlsMs = 3000;

    private readonly MainViewModel _main;
    private int _generation;
    private (int From, Task<Slide?> Ready)? _ahead;
    private CancellationTokenSource? _clock, _hide;
    private bool _disposed;

    public SlideshowViewModel(MainViewModel main, PhotoGridViewModel grid, SlideshowOptions options, int previewPixels)
    {
        _main = main;
        Grid = grid;
        Options = options;
        PreviewPixels = previewPixels;
    }

    public PhotoGridViewModel Grid { get; }
    public SlideshowOptions Options { get; }
    public int PreviewPixels { get; }
    /// <summary>The slideshow's size in device pixels, from the view: videos are decoded to fit it (at most 1920 across).</summary>
    public (double Width, double Height) StagePixels { get; set; } = (1920, 1080);

    [ObservableProperty] private Slide? _current;
    /// <summary>The grid index on screen; -1 before the first slide.</summary>
    [ObservableProperty] private int _index = -1;
    [ObservableProperty] private string _position = "";
    [ObservableProperty] private string _title = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowBar))] private bool _isPaused;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowBar))] private bool _controlsVisible = true;
    [ObservableProperty] private bool _isFullScreen;
    [ObservableProperty] private string? _message;
    /// <summary>The buttons are on screen: shown by moving the mouse, and always while paused.</summary>
    public bool ShowBar => ControlsVisible || IsPaused;

    /// <summary>A new slide is on screen: the one before it (to take away), the direction (1 forward, -1 back) and the transition.</summary>
    public event Action<Slide, Slide?, int, string>? Shown;

    private int Count => (int)Math.Min(int.MaxValue, Grid.Total);
    private int Wrap(int i) => Count == 0 ? 0 : ((i % Count) + Count) % Count;

    /// <summary>Shows the item at <paramref name="start"/> (or the next one that can be shown).</summary>
    public Task StartAsync(int start)
    {
        ShowControls();
        return GoAsync(Math.Clamp(start, 0, Math.Max(0, Count - 1)), 1);
    }

    [RelayCommand] private Task Next() => GoAsync(Wrap(Index + 1), 1);
    [RelayCommand] private Task Previous() => GoAsync(Wrap(Index - 1), -1);
    [RelayCommand] private void TogglePause() => SetPaused(!IsPaused);
    [RelayCommand] private void ToggleFullScreen() => _main.SetSlideshowFullScreen(!IsFullScreen);
    [RelayCommand] private void Close() => _main.CloseSlideshow();

    public void SetPaused(bool paused)
    {
        IsPaused = paused;
        if (Current?.Video is { } v) v.IsPaused = paused;
        if (paused) _clock?.Cancel();
        else RunClock();
        ShowControls();
    }

    /// <summary>Shows the buttons, and hides them again after a few seconds without the mouse moving.</summary>
    public void ShowControls()
    {
        ControlsVisible = true;
        _hide?.Cancel();
        var hide = _hide = new CancellationTokenSource();
        _ = Task.Delay(ControlsMs, hide.Token).ContinueWith(t => { if (!t.IsCanceled) ControlsVisible = false; },
            CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private async Task GoAsync(int i, int dir)
    {
        if (_disposed) return;
        if (Count == 0) { Message = "Nothing to show"; return; }
        var gen = ++_generation;
        _clock?.Cancel();
        // The next slide was made ready while the one before it was on screen.
        Slide? slide = null;
        if (_ahead is { } ahead)
        {
            _ahead = null;
            if (ahead.From == i && dir > 0) slide = await ahead.Ready;
            else _ = ahead.Ready.ContinueWith(t => t.Result?.Dispose(), TaskScheduler.Default);
            if (gen != _generation || _disposed) { slide?.Dispose(); return; }
        }
        for (var tries = 0; slide is null && tries < 20; tries++)
        {
            var found = await FindAsync(i, dir, gen);
            if (gen != _generation || _disposed) return;
            if (found is null) { Message = "No photos or videos to show"; return; }
            if (Current is null) Message = "Loading…";
            slide = await MakeAsync(found.Value.Index, found.Value.Item);
            if (gen != _generation || _disposed) { slide?.Dispose(); return; }
            if (slide is null) i = Wrap(found.Value.Index + dir); // it couldn't be shown: the one after it
        }
        if (slide is null) { Message = "These photos could not be loaded"; return; }
        Message = null;

        var old = Current;
        Current = slide;
        Index = slide.Index;
        Title = slide.Item.Title;
        Position = $"{slide.Index + 1:N0} of {Count:N0}";
        if (slide.Video is { } video)
        {
            video.IsPaused = IsPaused;
            video.Ended += () => { if (Current == slide && !IsPaused) _ = NextCommand.ExecuteAsync(null); };
        }
        if (old?.Video is { } oldVideo) oldVideo.IsPaused = true;
        var ms = old is null ? FirstMs : Options.Transition == SlideshowOptions.Fly ? FlyMs : FadeMs;
        Shown?.Invoke(slide, old, dir, old is null ? SlideshowOptions.Fade : Options.Transition);

        var from = Wrap(slide.Index + 1);
        if (from != slide.Index) _ahead = (from, PrepareAsync(from, gen));

        await Task.Delay(ms);
        if (gen == _generation && !_disposed) RunClock(); // a photo's time counts once it is fully on screen
        await Task.Delay(150); // the view has let go of it by now
        old?.Dispose();
    }

    private async Task<Slide?> PrepareAsync(int from, int gen)
    {
        var found = await FindAsync(from, 1, gen);
        return found is { } f && !_disposed ? await MakeAsync(f.Index, f.Item) : null;
    }

    /// <summary>Starts the time for the slide on screen: a photo's seconds, or a video's (unless it plays to its end).</summary>
    private void RunClock()
    {
        _clock?.Cancel();
        if (IsPaused || Current is not { } slide) return;
        if (slide.Video is not null && Options.VideosToEnd) return;
        var clock = _clock = new CancellationTokenSource();
        _ = Task.Delay(TimeSpan.FromSeconds(Options.Seconds), clock.Token).ContinueWith(t =>
        {
            if (!t.IsCanceled && Current == slide && !IsPaused && !_disposed) _ = NextCommand.ExecuteAsync(null);
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.FromCurrentSynchronizationContext());
    }

    /// <summary>The next photo or video from index i in direction dir, wrapping round; audio and empty items are passed over.</summary>
    private async Task<(int Index, ItemDto Item)?> FindAsync(int i, int dir, int gen)
    {
        for (var tries = 0; tries < Math.Min(Count, 400); tries++, i = Wrap(i + dir))
        {
            var item = await Grid.GetItemAsync(i);
            if (_disposed) return null;
            if (item is { PrimaryAssetId: not null, Kind: MediaKind.Image or MediaKind.Video }) return (i, item);
        }
        return null;
    }

    /// <summary>Makes a slide and waits until it can be shown: a photo's preview, or a video's first frame. Null if it can't.</summary>
    private async Task<Slide?> MakeAsync(int index, ItemDto item)
    {
        var lib = Grid.Library;
        var asset = await Task.Run(() => lib.Items.GetAsset(item.PrimaryAssetId!.Value));
        if (asset is null || !File.Exists(asset.Path)) return null;
        if (item.Kind == MediaKind.Video && lib.Ffmpeg.IsAvailable)
        {
            var (w, h) = VideoFrame();
            var player = new VideoPlayer(lib.Ffmpeg, asset.Path, item.Rotation, item.Squeeze, w, h);
            var slide = new Slide(index, item, null, player);
            player.IsPaused = true; // held after its first frame until it comes on screen
            if (await player.StartAsync(LoadTimeout)) return slide;
            slide.Dispose();
            return null;
        }
        // A photo, or a video's still frame when there is no ffmpeg to play it with.
        try
        {
            var path = await lib.Thumbnails.GetAsync(asset, PreviewPixels, item.Rotation, item.Squeeze);
            if (path is null) return null;
            var bitmap = await Task.Run(() => { using var s = File.OpenRead(path); return new Bitmap(s); });
            return new Slide(index, item, bitmap, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException) { return null; }
    }

    /// <summary>The frame videos are decoded to: the slideshow's shape, at most 1920 pixels across.</summary>
    internal (int Width, int Height) VideoFrame()
    {
        var (w, h) = StagePixels;
        if (w < 2 || h < 2) (w, h) = (1920, 1080);
        var k = Math.Min(1, 1920 / Math.Max(w, h));
        return ((int)(w * k), (int)(h * k));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _generation++;
        _clock?.Cancel();
        _hide?.Cancel();
        if (_ahead is { } ahead) _ = ahead.Ready.ContinueWith(t => t.Result?.Dispose(), TaskScheduler.Default);
        _ahead = null;
        Current?.Dispose();
    }
}
