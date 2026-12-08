using Gallery.Core.Models;
using Gallery.Develop;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;

namespace Gallery.Core.Services.Develop;

public sealed class LookException(string message) : Exception(message);

/// <summary>
/// Makes film looks from a sample photo for the editor (docs/raw-editor.md, "Film look"): the statistical match
/// (<see cref="FilmLook.Match"/>) always, and the learned look when SA-LUT's model is in
/// <c>{DataDir}/models/looks/look-sa-lut.onnx</c> (made by tools/LookModel/export_sa_lut.py). The learned look depends on
/// the photo too, so it needs the photo as edited so far.
/// </summary>
public sealed class LookService
{
    public const string ModelFile = "look-sa-lut.onnx";
    /// <summary>The longest edge a sample is decoded at: the statistics need no more.</summary>
    private const int SampleEdge = 1024;
    private const int NetworkSize = 512;

    private readonly ILogger<LookService> _log;
    private readonly HeifDecoder? _heif;
    private readonly DevelopService? _develop;
    private readonly ItemRepository? _items;
    private readonly SemaphoreSlim _one = new(1, 1);

    public LookService(GalleryOptions options, ILogger<LookService> log, HeifDecoder? heif = null, DevelopService? develop = null, ItemRepository? items = null)
    {
        _log = log;
        _heif = heif;
        _develop = develop;
        _items = items;
        ModelPath = Path.Combine(options.ResolvedDataDir, "models", "looks", ModelFile);
    }

    /// <summary>Where the learned look's model goes.</summary>
    public string ModelPath { get; }

    /// <summary>True when the learned look can be made.</summary>
    public bool LearnedAvailable => File.Exists(ModelPath);

    /// <summary>A sample file as 8-bit sRGB, at most <see cref="SampleEdge"/> pixels long. HEIC needs libheif.</summary>
    public async Task<Image<Rgb24>> LoadSampleAsync(Stream file, string name, CancellationToken ct = default)
    {
        using var ms = new MemoryStream();
        await file.CopyToAsync(ms, ct);
        Image<Rgb24> image;
        try { image = Image.Load<Rgb24>(ms.ToArray()); }
        catch (Exception ex) when (ex is UnknownImageFormatException or InvalidImageContentException or NotSupportedException)
        {
            image = await LoadHeifAsync(ms.ToArray(), name, ct) ?? throw new LookException($"{name} isn't a picture this can read (JPEG, PNG, WebP, TIFF{(_heif?.IsAvailable == true ? ", HEIC" : "")})");
        }
        image.Mutate(c => c.AutoOrient());
        if (Math.Max(image.Width, image.Height) > SampleEdge)
            image.Mutate(c => c.Resize(new ResizeOptions { Size = new Size(SampleEdge, SampleEdge), Mode = ResizeMode.Max }));
        return image;
    }

    private async Task<Image<Rgb24>?> LoadHeifAsync(byte[] bytes, string name, CancellationToken ct)
    {
        if (_heif?.IsAvailable != true || !(name.EndsWith(".heic", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".heif", StringComparison.OrdinalIgnoreCase))) return null;
        var temp = Path.Combine(Path.GetTempPath(), $"gallery-look-{Guid.NewGuid():N}.heic");
        try
        {
            await File.WriteAllBytesAsync(temp, bytes, ct);
            var (png, _) = await _heif.DecodeAsync(temp, png: true, ct);
            return png is null ? null : Image.Load<Rgb24>(png);
        }
        finally { try { File.Delete(temp); } catch (IOException) { } }
    }

    /// <summary>
    /// The look from <paramref name="sample"/>: the statistical table, and the learned one when the model is there and
    /// <paramref name="photo"/> (the picture as edited so far, without a look) is given. Which are on and the level are
    /// kept from <paramref name="previous"/> when it had a sample; a first look turns on the learned one if it was made.
    /// </summary>
    public async Task<LookSettings> CreateAsync(Image<Rgb24> sample, string name, Image<Rgb24>? photo, LookSettings? previous, CancellationToken ct = default)
    {
        var rgb = new byte[sample.Width * sample.Height * 3];
        sample.CopyPixelDataTo(rgb);
        var statistical = await Task.Run(() => FilmLook.Encode(FilmLook.Match(rgb)), ct);
        string? learned = null;
        if (photo is not null && LearnedAvailable)
        {
            await _one.WaitAsync(ct); // one at a time: a run takes about 4 s and 1.7 GB of memory at its peak
            try { learned = await Task.Run(() => FilmLook.Encode(RunModel(sample, photo)), ct); }
            finally { _one.Release(); }
        }
        var first = previous?.Sample is null;
        return new LookSettings
        {
            Sample = Path.GetFileName(name),
            Statistical = first ? learned is null : previous!.Statistical || previous.Learned && learned is null,
            Learned = learned is not null && (first || previous!.Learned),
            Level = previous?.Level ?? 100,
            StatisticalTable = statistical,
            LearnedTable = learned,
        }.Clamped();
    }

    /// <summary>
    /// For the web editor: the look for a library photo, which is rendered here with <paramref name="settings"/> (without
    /// their look) for the learned one.
    /// </summary>
    public async Task<LookSettings> CreateAsync(Image<Rgb24> sample, string name, Asset asset, DevelopSettings settings, CancellationToken ct = default)
    {
        Image<Rgb24>? photo = null;
        try
        {
            if (LearnedAvailable && _develop is not null && _items is not null) photo = await RenderAsync(asset, settings, ct);
            return await CreateAsync(sample, name, photo, settings.Look, ct);
        }
        finally { photo?.Dispose(); }
    }

    /// <summary>The photo as edited so far, without a look, from its smaller editing copy.</summary>
    private async Task<Image<Rgb24>> RenderAsync(Asset asset, DevelopSettings settings, CancellationToken ct)
    {
        var (rotation, squeeze) = _items!.GetViewForAsset(asset.Id);
        var path = await _develop!.GetSourceAsync(asset, DevelopService.Sizes[0], rotation, squeeze, ct);
        byte[] bytes;
        await using (var fs = File.OpenRead(path))
        await using (var gz = new System.IO.Compression.GZipStream(fs, System.IO.Compression.CompressionMode.Decompress))
        using (var ms = new MemoryStream()) { await gz.CopyToAsync(ms, ct); bytes = ms.ToArray(); }
        var s = settings.Clamped() with { Look = null };
        var image = Geometry.Apply(LinearImage.FromGdev(bytes), s.Crop);
        if (Math.Max(image.Width, image.Height) > 1024) image = image.FitWithin(1024, 1024);
        var rgba = new byte[image.Width * image.Height * 4];
        new Renderer().Render(image, s, rgba);
        using var full = Image.LoadPixelData<Rgba32>(rgba, image.Width, image.Height);
        return full.CloneAs<Rgb24>();
    }

    /// <summary>SA-LUT's global look (17³, red fastest) for the photo, from the sample.</summary>
    private float[] RunModel(Image<Rgb24> sample, Image<Rgb24> photo)
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        using var options = new SessionOptions { GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL };
        InferenceSession session;
        try { session = new InferenceSession(ModelPath, options); }
        catch (OnnxRuntimeException ex) { throw new LookException($"the learned look's model can't be loaded ({ex.Message.Split('\n')[0]})"); }
        using (session)
        {
            if (!session.InputMetadata.ContainsKey("style") || !session.InputMetadata.ContainsKey("photo") || !session.OutputMetadata.ContainsKey("lut"))
                throw new LookException($"{ModelFile} isn't the learned look's model (it needs inputs style and photo, output lut)");
            using var results = session.Run([
                NamedOnnxValue.CreateFromTensor("style", Tensor(sample)),
                NamedOnnxValue.CreateFromTensor("photo", Tensor(photo)),
            ]);
            var lut = results.First(r => r.Name == "lut").AsTensor<float>();
            const int n = FilmLook.Size;
            if (lut.Length != 3L * FilmLook.Entries) throw new LookException($"{ModelFile} gave a table of {lut.Length} values; expected {3 * FilmLook.Entries}");
            // The model gives [channel, blue, green, red]; the editor keeps the three channels of an entry together.
            var flat = lut.ToArray();
            var table = new float[3 * FilmLook.Entries];
            for (var c = 0; c < 3; c++)
                for (var i = 0; i < FilmLook.Entries; i++)
                    table[i * 3 + c] = flat[c * FilmLook.Entries + i];
            _log.LogInformation("Film look: learned look made in {Ms} ms ({N}³ table)", started.ElapsedMilliseconds, n);
            return table;
        }
    }

    /// <summary>A picture squeezed to the network's 512 × 512, as [1, 3, 512, 512] in 0..1.</summary>
    private static DenseTensor<float> Tensor(Image<Rgb24> image)
    {
        using var small = image.Clone(c => c.Resize(new ResizeOptions { Size = new Size(NetworkSize, NetworkSize), Mode = ResizeMode.Stretch, Sampler = KnownResamplers.Triangle }));
        var t = new DenseTensor<float>([1, 3, NetworkSize, NetworkSize]);
        var plane = NetworkSize * NetworkSize;
        var memory = t.Buffer;
        small.ProcessPixelRows(rows =>
        {
            var buffer = memory.Span;
            for (var y = 0; y < rows.Height; y++)
            {
                var row = rows.GetRowSpan(y);
                for (var x = 0; x < row.Length; x++)
                {
                    var i = y * NetworkSize + x;
                    buffer[i] = row[x].R / 255f;
                    buffer[plane + i] = row[x].G / 255f;
                    buffer[2 * plane + i] = row[x].B / 255f;
                }
            }
        });
        return t;
    }
}
