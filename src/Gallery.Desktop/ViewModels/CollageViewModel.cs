using Avalonia.Media;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Gallery.Core.Services;
using Gallery.Desktop.Services;

namespace Gallery.Desktop.ViewModels;

/// <summary>One photo in the collage preview: where it goes, in the collage's own pixels, with its frame.</summary>
public sealed partial class CollageTile : ObservableObject
{
    public CollageTile(CollageService.Photo photo) => Photo = photo;

    public CollageService.Photo Photo { get; }
    public long ItemId => Photo.Item.Id;
    /// <summary>The thumbnail size asked for, and the one held from the library's loader (0: none).</summary>
    internal int Asked, Held;

    // The tile with its frame: the photo sits inside, Padding in from each edge.
    [ObservableProperty] private double _x;
    [ObservableProperty] private double _y;
    [ObservableProperty] private double _width;
    [ObservableProperty] private double _height;
    [ObservableProperty] private Avalonia.Thickness _padding;
    [ObservableProperty] private IBrush _frame = Brushes.Transparent;
    [ObservableProperty] private Bitmap? _image;
}

/// <summary>
/// The collage maker, as in the web gallery: up to nine selected photos, whole, in one picture. The photos are laid out
/// by <see cref="Collage"/> in the order they were picked; Rearrange steps through other layouts. The preview is drawn
/// from thumbnails and the saved JPEG from the originals. The choices are remembered for next time.
/// </summary>
public sealed partial class CollageViewModel : ViewModelBase, IDisposable
{
    public const int MinWidth = 100, MostSpace = 2000;

    /// <summary>Colours offered for the background and the frames (any #rrggbb can be typed too).</summary>
    public static IReadOnlyList<string> Swatches { get; } = ["#ffffff", "#f3efe6", "#c8c8c8", "#808080", "#2b2b2b", "#000000"];

    private readonly MainViewModel _main;
    private readonly LibraryHost _library;
    private readonly IReadOnlyList<long> _itemIds;
    private List<CollageService.Photo> _photos = [];
    private IReadOnlyList<Collage.Arrangement> _arrangements = [];
    private Collage.Layout? _layout;
    private bool _loading = true, _disposed;

    public CollageViewModel(MainViewModel main, LibraryHost library, IReadOnlyList<long> itemIds, CollageOptions options)
    {
        _main = main;
        _library = library;
        _itemIds = itemIds;
        Options = options;
        _widthValue = options.Width;
        _spaced = options.Spaced;
        _gapValue = options.Gap;
        _background = options.Background;
        _bordered = options.Bordered;
        _borderValue = options.Border;
        _borderColour = options.BorderColour;
    }

    public CollageOptions Options { get; }
    public System.Collections.ObjectModel.ObservableCollection<CollageTile> Tiles { get; } = new();
    /// <summary>The preview's size in device pixels, from the view: thumbnails are picked to be sharp at it.</summary>
    public (double Width, double Height) StagePixels { get; set; } = (1200, 800);

    [ObservableProperty] private decimal? _widthValue;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(Spacing))] private bool _spaced;
    [ObservableProperty] private decimal? _gapValue;
    [ObservableProperty] private string _background;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(Framing))] private bool _bordered;
    [ObservableProperty] private decimal? _borderValue;
    [ObservableProperty] private string _borderColour;

    [ObservableProperty] private double _layoutWidth = 1;
    [ObservableProperty] private double _layoutHeight = 1;
    [ObservableProperty] private IBrush _canvasBrush = Brushes.White;
    [ObservableProperty] private string _sizeText = "";
    [ObservableProperty] private bool _isTooBig;
    [ObservableProperty] private string _variantText = "";
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(RearrangeCommand))] private int _variants;
    [ObservableProperty] private int _variant;
    [ObservableProperty] private string? _message = "Laying out the photos…";
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(SaveCommand))] private bool _canSave;
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(SaveCommand))] private bool _isSaving;
    [ObservableProperty] private string _state = "";
    [ObservableProperty] private bool _isError;
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(RevealCommand))] private string? _savedPath;
    public bool HasPreview => Message is null;

    /// <summary>For the radio buttons: seamless or spaced, borderless or bordered.</summary>
    public bool Seamless { get => !Spaced; set => Spaced = !value; }
    public bool Borderless { get => !Bordered; set => Bordered = !value; }
    public string Spacing => Spaced ? "spaced" : "seamless";
    public string Framing => Bordered ? "bordered" : "borderless";

    partial void OnMessageChanged(string? value) => OnPropertyChanged(nameof(HasPreview));

    protected override void OnPropertyChanged(System.ComponentModel.PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        switch (e.PropertyName)
        {
            case nameof(Spaced): OnPropertyChanged(nameof(Seamless)); Lay(); break;
            case nameof(Bordered): OnPropertyChanged(nameof(Borderless)); Lay(); break;
            case nameof(WidthValue) or nameof(GapValue) or nameof(BorderValue): Lay(); break;
            case nameof(Background) or nameof(BorderColour): Paint(); Remember(); break;
        }
    }

    /// <summary>Reads the photos (only photos: other items are left out) and their shapes, and lays them out.</summary>
    public async Task LoadAsync()
    {
        var count = _itemIds.Count;
        if (count == 0) { Message = $"Select up to {Collage.MaxPhotos} photos first"; return; }
        if (count > 4 * Collage.MaxPhotos) { Message = $"A collage holds up to {Collage.MaxPhotos} photos; {count:N0} items are selected"; return; }
        try
        {
            var collages = _library.Collages;
            _photos = await Task.Run(() => collages.PhotosAsync(_itemIds, forViewers: false));
            if (_disposed) return;
            if (_photos.Count == 0) { Message = "None of the selected items is a photo"; return; }
            if (_photos.Count > Collage.MaxPhotos) { Message = $"A collage holds up to {Collage.MaxPhotos} photos; {_photos.Count} are selected. Unselect some and try again."; return; }
            var photos = _photos;
            _arrangements = await Task.Run(() => collages.Arrange(photos));
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            Message = $"Could not read the photos: {ex.Message}";
            return;
        }
        if (_disposed) return;
        foreach (var p in _photos) Tiles.Add(new CollageTile(p));
        Variants = _arrangements.Count;
        _loading = false;
        Lay();
    }

    [RelayCommand(CanExecute = nameof(CanRearrange))]
    private void Rearrange()
    {
        Variant = (Variant + 1) % Math.Max(1, Variants);
        Lay();
    }

    private bool CanRearrange() => Variants > 1;

    [RelayCommand] private void SetBackground(string colour) => Background = colour;
    [RelayCommand] private void SetBorderColour(string colour) => BorderColour = colour;
    [RelayCommand] private void Close() => _main.CloseCollage();

    private int Gap => Spaced ? (int)Math.Clamp(GapValue ?? Options.Gap, 1, MostSpace) : 0;
    private int Border => Bordered ? (int)Math.Clamp(BorderValue ?? Options.Border, 1, MostSpace) : 0;

    /// <summary>Lays the photos out for the width, spacing and borders chosen, and shows the result.</summary>
    private void Lay()
    {
        if (_loading || _disposed) return;
        Remember();
        var width = (int)Math.Clamp(WidthValue ?? Options.Width, MinWidth, Collage.MaxWidth);
        var layout = _arrangements[Variant].At(new Collage.Options(width, Gap, Border));
        _layout = layout;
        if (layout is null)
        {
            Message = "The spacing and borders leave no room for the photos at this width. Make it wider, or the spacing smaller.";
            CanSave = false;
            SizeText = VariantText = "";
            return;
        }
        Message = null;
        LayoutWidth = layout.Width;
        LayoutHeight = layout.Height;
        var b = Border;
        foreach (var t in layout.Tiles)
        {
            var tile = Tiles.First(x => x.Photo == _photos[t.Photo]);
            tile.X = t.X - b;
            tile.Y = t.Y - b;
            tile.Width = t.Width + 2 * b;
            tile.Height = t.Height + 2 * b;
            tile.Padding = new Avalonia.Thickness(b);
        }
        Paint();
        LoadThumbs();

        IsTooBig = (long)layout.Width * layout.Height > Collage.MaxPixels;
        var leftOut = _itemIds.Distinct().Count() - _photos.Count;
        SizeText = $"{layout.Width:N0} × {layout.Height:N0} px"
            + (IsTooBig ? $" — over {Collage.MaxPixels / 1_000_000} megapixels, so make it narrower" : "")
            + (leftOut > 0 ? $" · {Format.Count(leftOut, "selected item is not a photo and is", "selected items are not photos and are")} left out" : "");
        VariantText = Variants > 1 ? $"Layout {Variant + 1} of {Variants}" : "The only layout";
        CanSave = !IsTooBig;
    }

    /// <summary>The colours: the background between photos, and each photo's frame.</summary>
    private void Paint()
    {
        var background = Brush(Background, Options.Background);
        var frame = Brush(BorderColour, Options.BorderColour);
        // Seamless and bordered, the frames touch: show their colour behind, so rounding leaves no hairlines.
        CanvasBrush = Spaced ? background : Bordered ? frame : Brushes.Black;
        foreach (var tile in Tiles) tile.Frame = Bordered ? frame : Brushes.Transparent;
    }

    private static IBrush Brush(string colour, string fallback) =>
        new SolidColorBrush(Color.TryParse(colour, out var c) ? c : Color.Parse(fallback));

    /// <summary>Keeps the choices for next time (an invalid colour or number keeps the last good one).</summary>
    private void Remember()
    {
        if (WidthValue is { } w) Options.Width = (int)Math.Clamp(w, MinWidth, Collage.MaxWidth);
        Options.Spaced = Spaced;
        if (GapValue is { } g) Options.Gap = (int)Math.Clamp(g, 1, MostSpace);
        Options.Bordered = Bordered;
        if (BorderValue is { } bv) Options.Border = (int)Math.Clamp(bv, 1, MostSpace);
        if (IsHex(Background)) Options.Background = Background.ToLowerInvariant();
        if (IsHex(BorderColour)) Options.BorderColour = BorderColour.ToLowerInvariant();
    }

    private static bool IsHex(string s) => s.Length == 7 && s[0] == '#' && s.Skip(1).All(Uri.IsHexDigit);

    /// <summary>Gives each photo a thumbnail sharp enough for its size in the preview (a larger one when it grows).</summary>
    private void LoadThumbs()
    {
        if (_layout is not { } layout) return;
        var (sw, sh) = StagePixels;
        var scale = Math.Min(sw / layout.Width, sh / layout.Height);
        foreach (var tile in Tiles)
        {
            var need = Math.Max(tile.Width, tile.Height) * scale;
            var size = ThumbnailService.AllowedSizes.FirstOrDefault(z => z >= need, ThumbnailService.AllowedSizes[^1]);
            if (tile.Asked >= size) continue;
            _ = LoadThumbAsync(tile, size);
        }
    }

    /// <summary>The preview's size changed.</summary>
    public void SetStage(double width, double height)
    {
        if (width < 2 || height < 2) return;
        StagePixels = (width, height);
        LoadThumbs();
    }

    private async Task LoadThumbAsync(CollageTile tile, int size)
    {
        var p = tile.Photo;
        tile.Asked = size;
        Bitmap? bitmap;
        try { bitmap = await _library.Loader.AcquireAsync(p.Asset.Id, p.Asset.Hash, p.Item.Rotation, p.Item.Squeeze, size); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException) { bitmap = null; }
        if (bitmap is null) { if (tile.Asked == size) tile.Asked = tile.Held; return; }
        if (_disposed || tile.Asked != size) { _library.Loader.Release(p.Asset.Hash, p.Item.Rotation, p.Item.Squeeze, size); return; }
        var old = tile.Held;
        tile.Held = size;
        tile.Image = bitmap;
        if (old > 0) _library.Loader.Release(p.Asset.Hash, p.Item.Rotation, p.Item.Squeeze, old);
    }

    /// <summary>Draws the collage from the originals and saves it as a JPEG where the person chooses.</summary>
    [RelayCommand(CanExecute = nameof(CanSaveNow))]
    private async Task SaveAsync()
    {
        if (_layout is not { } layout || _main.Shell is not { } shell) return;
        var path = await shell.PickSaveFileAsync("Save the collage", $"collage-{DateTime.Now:yyyy-MM-dd-HHmmss}.jpg", Options.Folder);
        if (path is null || _disposed) return;
        var background = SixLabors.ImageSharp.Color.TryParseHex(Options.Background, out var bg) ? bg : SixLabors.ImageSharp.Color.White;
        var frame = SixLabors.ImageSharp.Color.TryParseHex(Options.BorderColour, out var fr) ? fr : SixLabors.ImageSharp.Color.White;
        var photos = _photos;
        var border = Border;
        var collages = _library.Collages;
        IsSaving = true;
        IsError = false;
        SavedPath = null;
        State = "Making the collage from the originals…";
        try
        {
            var bytes = await Task.Run(async () =>
            {
                using var img = await collages.RenderAsync(photos, layout, border, background, frame);
                var tmp = path + ".part";
                try
                {
                    await using (var file = File.Create(tmp)) await CollageService.SaveJpegAsync(img, file);
                    File.Move(tmp, path, overwrite: true);
                }
                finally { if (File.Exists(tmp)) File.Delete(tmp); }
                return new FileInfo(path).Length;
            });
            Options.Folder = Path.GetDirectoryName(path);
            _main.SaveSettings();
            SavedPath = path;
            State = $"Saved {Path.GetFileName(path)} ({Format.Bytes(bytes)})";
        }
        catch (Exception ex) when (ex is CollageException or IOException or UnauthorizedAccessException or SixLabors.ImageSharp.ImageFormatException)
        {
            IsError = true;
            State = ex is CollageException ? ex.Message : $"Could not save the collage: {ex.Message}";
        }
        finally { IsSaving = false; }
    }

    private bool CanSaveNow() => CanSave && !IsSaving;

    [RelayCommand(CanExecute = nameof(CanReveal))]
    private Task Reveal() => SavedPath is { } p && _main.Shell is { } shell ? shell.RevealAsync(p) : Task.CompletedTask;

    private bool CanReveal() => SavedPath is not null;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var tile in Tiles)
        {
            tile.Image = null;
            if (tile.Held > 0) _library.Loader.Release(tile.Photo.Asset.Hash, tile.Photo.Item.Rotation, tile.Photo.Item.Squeeze, tile.Held);
            tile.Held = tile.Asked = 0;
        }
    }
}
