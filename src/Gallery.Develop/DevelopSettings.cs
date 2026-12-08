using System.Text.Json;
using System.Text.Json.Serialization;

namespace Gallery.Develop;

/// <summary>Groups of settings that recipes save and apply.</summary>
[Flags]
public enum DevelopSections
{
    None = 0,
    WhiteBalance = 1,
    /// <summary>Exposure, contrast, brightness, highlights, shadows.</summary>
    Tone = 2,
    /// <summary>Saturation, vibrance.</summary>
    Color = 4,
    Curves = 8,
    /// <summary>Noise reduction, sharpening.</summary>
    Detail = 16,
    /// <summary>The film look (its tables, which are on, and the level), the colour balance and curves after it, and film grain.</summary>
    Look = 32,
    All = WhiteBalance | Tone | Color | Curves | Detail | Look,
}

public sealed record WhiteBalanceSettings
{
    /// <summary>-100..100, relative to as-shot: positive is warmer.</summary>
    public double Temperature { get; init; }
    /// <summary>-100..100, relative to as-shot: positive is more magenta, negative more green.</summary>
    public double Tint { get; init; }
}

/// <summary>A tone curve: points (x, y) in 0..1 on display values. A smooth, non-decreasing curve is drawn through them.</summary>
public sealed record CurveSettings
{
    public static readonly double[][] Identity = [[0, 0], [1, 1]];

    public double[][] Rgb { get; init; } = Identity;
    public double[][] Red { get; init; } = Identity;
    public double[][] Green { get; init; } = Identity;
    public double[][] Blue { get; init; } = Identity;

    [JsonIgnore]
    public bool IsIdentity => IsLine(Rgb) && IsLine(Red) && IsLine(Green) && IsLine(Blue);

    private static bool IsLine(double[][] points) => points.All(p => p.Length == 2 && Math.Abs(p[0] - p[1]) < 1e-9);

    public bool Equals(CurveSettings? other) =>
        other is not null && Same(Rgb, other.Rgb) && Same(Red, other.Red) && Same(Green, other.Green) && Same(Blue, other.Blue);

    public override int GetHashCode() => HashCode.Combine(Rgb.Length, Red.Length, Green.Length, Blue.Length);

    private static bool Same(double[][] a, double[][] b) => a.Length == b.Length && a.Zip(b).All(p => p.First.SequenceEqual(p.Second));
}

/// <summary>
/// Colour balance after the film look (see <see cref="Finish"/>), as in Photoshop: for the shadows, midtones and
/// highlights, how far toward red, green and blue (or their opposites) the colours move.
/// </summary>
public sealed record ColorBalanceSettings
{
    public BalanceRange Shadows { get; init; } = new();
    public BalanceRange Midtones { get; init; } = new();
    public BalanceRange Highlights { get; init; } = new();
    /// <summary>Keep each pixel's brightness: only its colour moves.</summary>
    public bool PreserveLuminosity { get; init; } = true;

    [JsonIgnore]
    public bool IsIdentity => Shadows.IsZero && Midtones.IsZero && Highlights.IsZero;
}

/// <summary>One tonal range of <see cref="ColorBalanceSettings"/>.</summary>
public sealed record BalanceRange
{
    /// <summary>-100..100: cyan (negative) to red.</summary>
    public double Red { get; init; }
    /// <summary>-100..100: magenta (negative) to green.</summary>
    public double Green { get; init; }
    /// <summary>-100..100: yellow (negative) to blue.</summary>
    public double Blue { get; init; }

    [JsonIgnore]
    public bool IsZero => Red == 0 && Green == 0 && Blue == 0;
}

/// <summary>
/// Film grain, the last step of a render (see <see cref="Grain"/>): strongest in the midtones and none at pure black or
/// white, mostly alike in the three colours, uneven, with a level for each tonal range. Off while the amount is 0.
/// </summary>
public sealed record GrainSettings
{
    /// <summary>The amount of medium grain, about that of ISO 400 film.</summary>
    public const double Medium = 50;

    /// <summary>0..100: how strong. 50 is medium grain, about ISO 400 film; 0 is none.</summary>
    public double Amount { get; init; }
    /// <summary>0.3..3: the grain's size, in pixels of a 24-megapixel picture (scaled with the size rendered).</summary>
    public double Size { get; init; } = 0.85;
    /// <summary>0..100: how uneven: from even grain to patches of coarser grain next to finer ones.</summary>
    public double Roughness { get; init; } = 50;
    /// <summary>0..100: how much grain each colour has of its own (as film's dye clouds) instead of all three alike.</summary>
    public double Color { get; init; } = 12;
    /// <summary>0..100: the grain's level in the shadows.</summary>
    public double Shadows { get; init; } = 80;
    /// <summary>0..100: the grain's level in the midtones.</summary>
    public double Midtones { get; init; } = 100;
    /// <summary>0..100: the grain's level in the highlights.</summary>
    public double Highlights { get; init; } = 60;

    [JsonIgnore]
    public bool IsOff => Amount <= 0 || Shadows <= 0 && Midtones <= 0 && Highlights <= 0;
}

public sealed record NoiseReductionSettings
{
    /// <summary>0..100.</summary>
    public double Luminance { get; init; }
    /// <summary>0..100.</summary>
    public double Color { get; init; }
}

public sealed record SharpeningSettings
{
    /// <summary>0..150.</summary>
    public double Amount { get; init; }
    /// <summary>0.5..3, in pixels of a 24-megapixel picture (scaled with the size rendered).</summary>
    public double Radius { get; init; } = 1.0;
    /// <summary>0..100: how much of the flat areas (sky, skin) are left unsharpened.</summary>
    public double Masking { get; init; }
}

/// <summary>
/// A film look made from a sample photo (see <see cref="FilmLook"/>): a statistical match and a learned look, each
/// switched on or off, with one level for how far they move the picture. The tables are kept here, so the look needs
/// nothing else wherever the settings go.
/// </summary>
public sealed record LookSettings
{
    public const double MaxLevel = 100;

    /// <summary>The sample's file name, shown in the editor.</summary>
    public string? Sample { get; init; }
    public bool Statistical { get; init; }
    public bool Learned { get; init; }
    /// <summary>0..100: how much of the look is applied.</summary>
    public double Level { get; init; } = 100;
    /// <summary>The statistical match (<see cref="FilmLook.Encode"/>).</summary>
    public string? StatisticalTable { get; init; }
    /// <summary>The learned look (<see cref="FilmLook.Encode"/>), when the model was there to make it.</summary>
    public string? LearnedTable { get; init; }

    [JsonIgnore]
    public bool IsIdentity => Level <= 0 || !(Statistical && StatisticalTable is not null || Learned && LearnedTable is not null);

    public LookSettings Clamped()
    {
        var statistical = FilmLook.IsTable(StatisticalTable) ? StatisticalTable : null;
        var learned = FilmLook.IsTable(LearnedTable) ? LearnedTable : null;
        return new LookSettings
        {
            Sample = statistical is null && learned is null ? null : Sample?.Trim() is { Length: > 0 } name ? name[..Math.Min(200, name.Length)] : null,
            Statistical = Statistical && statistical is not null,
            Learned = Learned && learned is not null,
            Level = double.IsFinite(Level) ? Math.Clamp(Level, 0, MaxLevel) : 100,
            StatisticalTable = statistical,
            LearnedTable = learned,
        };
    }
}

/// <summary>
/// Crop and straighten (see <see cref="Geometry"/>). The picture is rotated around its centre by <see cref="Angle"/>, and
/// a level rectangle is cut from it, which straightens the photo. The edges are fractions of the upright picture's width
/// and height, measured in the rotated picture, so the same crop fits an editing copy, a 100% crop and an export of any
/// size. Left out of every recipe section, since a crop belongs to its own photo.
/// </summary>
public sealed record CropSettings
{
    /// <summary>Degrees, -45..45: positive rotates the picture clockwise.</summary>
    public double Angle { get; init; }
    public double Left { get; init; }
    public double Top { get; init; }
    public double Right { get; init; } = 1;
    public double Bottom { get; init; } = 1;
    /// <summary>
    /// The editor's ratio lock: "free", "original" or "w:h" (e.g. "3:2"), in either order. The crop's own shape tells
    /// whether it is portrait or landscape. Only the editor reads it.
    /// </summary>
    public string? Aspect { get; init; }

    [JsonIgnore]
    public bool IsIdentity => Angle == 0 && Left <= 0 && Top <= 0 && Right >= 1 && Bottom >= 1;

    /// <summary>The smallest crop, as a fraction of a side.</summary>
    public const double MinSide = 0.01;

    public CropSettings Clamped()
    {
        double l = F(Left, 0), t = F(Top, 0), r = F(Right, 1), b = F(Bottom, 1);
        if (r - l < MinSide) (l, r) = (Math.Min(l, 1 - MinSide), Math.Min(l, 1 - MinSide) + MinSide);
        if (b - t < MinSide) (t, b) = (Math.Min(t, 1 - MinSide), Math.Min(t, 1 - MinSide) + MinSide);
        var angle = double.IsFinite(Angle) ? Math.Clamp(Math.Round(Angle, 2), -45, 45) : 0;
        var aspect = Aspect is "free" or "original" || Ratio(Aspect) is not null ? Aspect : null;
        return new CropSettings { Angle = angle, Left = l, Top = t, Right = r, Bottom = b, Aspect = aspect };
    }

    /// <summary>"3:2" → 1.5 (whole numbers 1–9999 each side); null when it is not such a ratio.</summary>
    public static double? Ratio(string? aspect)
    {
        var parts = aspect?.Split(':');
        return parts is [var w, var h] && Whole(w) is { } a && Whole(h) is { } b ? (double)a / b : null;
        static int? Whole(string s) => s.Length is >= 1 and <= 4 && s[0] != '0' && s.All(char.IsAsciiDigit) ? int.Parse(s) : null;
    }

    private static double F(double v, double fallback) => double.IsFinite(v) ? Math.Clamp(v, 0, 1) : fallback;
}

/// <summary>
/// An edit: the slider values, saved as JSON (see docs/raw-editor.md, "Settings format"). Missing fields mean defaults,
/// so settings saved by older versions still load.
/// </summary>
public sealed record DevelopSettings
{
    public const int CurrentVersion = 1;
    /// <summary>Nothing applied: a JPEG (or other toned photo) renders as it is.</summary>
    public static readonly DevelopSettings Default = new();
    /// <summary>Starting settings for a RAW: some colour noise reduction and output sharpening, as raw converters use.</summary>
    public static readonly DevelopSettings RawDefault = new() { NoiseReduction = new() { Color = 25 }, Sharpening = new() { Amount = 40 } };

    /// <summary>The starting settings for a photo with no saved edit.</summary>
    public static DevelopSettings DefaultFor(bool raw) => raw ? RawDefault : Default;

    public int Version { get; init; } = CurrentVersion;
    public WhiteBalanceSettings WhiteBalance { get; init; } = new();
    /// <summary>Stops, -5..5.</summary>
    public double Exposure { get; init; }
    /// <summary>-100..100.</summary>
    public double Contrast { get; init; }
    /// <summary>-100..100: moves midtones up or down; pure black and white stay the same.</summary>
    public double Brightness { get; init; }
    /// <summary>-100..100: negative restores highlight detail.</summary>
    public double Highlights { get; init; }
    /// <summary>-100..100: positive lifts shadows.</summary>
    public double Shadows { get; init; }
    /// <summary>-100..100.</summary>
    public double Saturation { get; init; }
    /// <summary>-100..100: like saturation, but holds back colours that are already strong, and skin tones.</summary>
    public double Vibrance { get; init; }
    public CurveSettings Curves { get; init; } = new();
    public NoiseReductionSettings NoiseReduction { get; init; } = new();
    public SharpeningSettings Sharpening { get; init; } = new();
    public CropSettings Crop { get; init; } = new();
    /// <summary>Curves on the result of the film look and colour balance: the last change to the colours.</summary>
    public CurveSettings PostCurves { get; init; } = new();
    /// <summary>Colour balance on the result of the film look.</summary>
    public ColorBalanceSettings ColorBalance { get; init; } = new();
    /// <summary>Film grain on the finished picture.</summary>
    public GrainSettings Grain { get; init; } = new();
    /// <summary>The film look, or null for none (left out of the JSON).</summary>
    public LookSettings? Look { get; init; }

    public static DevelopSettings Parse(string json) => (JsonSerializer.Deserialize(json, DevelopJson.Default.DevelopSettings) ?? new DevelopSettings()).Clamped();

    public string ToJson() => JsonSerializer.Serialize(this, DevelopJson.Default.DevelopSettings);

    /// <summary>A copy of these settings with every value inside its range and valid curves.</summary>
    public DevelopSettings Clamped() => this with
    {
        Version = CurrentVersion,
        WhiteBalance = new WhiteBalanceSettings { Temperature = C(WhiteBalance?.Temperature, 100), Tint = C(WhiteBalance?.Tint, 100) },
        Exposure = C(Exposure, 5),
        Contrast = C(Contrast, 100), Brightness = C(Brightness, 100), Highlights = C(Highlights, 100), Shadows = C(Shadows, 100),
        Saturation = C(Saturation, 100), Vibrance = C(Vibrance, 100),
        Curves = new CurveSettings { Rgb = Points(Curves?.Rgb), Red = Points(Curves?.Red), Green = Points(Curves?.Green), Blue = Points(Curves?.Blue) },
        NoiseReduction = new NoiseReductionSettings
        {
            Luminance = Math.Clamp(NoiseReduction?.Luminance ?? 0, 0, 100),
            Color = Math.Clamp(NoiseReduction?.Color ?? 0, 0, 100),
        },
        Sharpening = new SharpeningSettings
        {
            Amount = Math.Clamp(Sharpening?.Amount ?? 0, 0, 150),
            Radius = Math.Clamp(Sharpening?.Radius ?? 1, 0.5, 3),
            Masking = Math.Clamp(Sharpening?.Masking ?? 0, 0, 100),
        },
        Crop = (Crop ?? new CropSettings()).Clamped(),
        PostCurves = new CurveSettings { Rgb = Points(PostCurves?.Rgb), Red = Points(PostCurves?.Red), Green = Points(PostCurves?.Green), Blue = Points(PostCurves?.Blue) },
        ColorBalance = new ColorBalanceSettings
        {
            Shadows = Range(ColorBalance?.Shadows), Midtones = Range(ColorBalance?.Midtones), Highlights = Range(ColorBalance?.Highlights),
            PreserveLuminosity = ColorBalance?.PreserveLuminosity ?? true,
        },
        Grain = new GrainSettings
        {
            Amount = P(Grain?.Amount, 0), Size = F(Grain?.Size, 0.85, 0.3, 3), Roughness = P(Grain?.Roughness, 50), Color = P(Grain?.Color, 12),
            Shadows = P(Grain?.Shadows, 80), Midtones = P(Grain?.Midtones, 100), Highlights = P(Grain?.Highlights, 60),
        },
        Look = Look?.Clamped() is { } look && (look.StatisticalTable ?? look.LearnedTable) is not null ? look : null,
    };

    private static BalanceRange Range(BalanceRange? r) => new() { Red = C(r?.Red, 100), Green = C(r?.Green, 100), Blue = C(r?.Blue, 100) };

    /// <summary>A 0..100 value, or the fallback when it is missing or not a number.</summary>
    private static double P(double? v, double fallback) => F(v, fallback, 0, 100);

    private static double F(double? v, double fallback, double min, double max) => v is { } x && double.IsFinite(x) ? Math.Clamp(x, min, max) : fallback;

    private static double C(double? v, double limit) => v is { } x && double.IsFinite(x) ? Math.Clamp(x, -limit, limit) : 0;

    /// <summary>Curve points inside 0..1, sorted by x, one per x; fewer than two points means a straight line.</summary>
    private static double[][] Points(double[][]? points)
    {
        var list = (points ?? []).Where(p => p is { Length: 2 } && double.IsFinite(p[0]) && double.IsFinite(p[1]))
            .Select(p => new[] { Math.Clamp(p[0], 0, 1), Math.Clamp(p[1], 0, 1) })
            .GroupBy(p => Math.Round(p[0], 4)).Select(g => g.Last()).OrderBy(p => p[0]).ToArray();
        return list.Length >= 2 ? list : CurveSettings.Identity;
    }

    /// <summary>These settings with the given sections taken from <paramref name="other"/> (a recipe being applied).</summary>
    public DevelopSettings With(DevelopSettings other, DevelopSections sections) => this with
    {
        WhiteBalance = sections.HasFlag(DevelopSections.WhiteBalance) ? other.WhiteBalance : WhiteBalance,
        Exposure = sections.HasFlag(DevelopSections.Tone) ? other.Exposure : Exposure,
        Contrast = sections.HasFlag(DevelopSections.Tone) ? other.Contrast : Contrast,
        Brightness = sections.HasFlag(DevelopSections.Tone) ? other.Brightness : Brightness,
        Highlights = sections.HasFlag(DevelopSections.Tone) ? other.Highlights : Highlights,
        Shadows = sections.HasFlag(DevelopSections.Tone) ? other.Shadows : Shadows,
        Saturation = sections.HasFlag(DevelopSections.Color) ? other.Saturation : Saturation,
        Vibrance = sections.HasFlag(DevelopSections.Color) ? other.Vibrance : Vibrance,
        Curves = sections.HasFlag(DevelopSections.Curves) ? other.Curves : Curves,
        NoiseReduction = sections.HasFlag(DevelopSections.Detail) ? other.NoiseReduction : NoiseReduction,
        Sharpening = sections.HasFlag(DevelopSections.Detail) ? other.Sharpening : Sharpening,
        Look = sections.HasFlag(DevelopSections.Look) ? other.Look : Look,
        PostCurves = sections.HasFlag(DevelopSections.Look) ? other.PostCurves : PostCurves,
        ColorBalance = sections.HasFlag(DevelopSections.Look) ? other.ColorBalance : ColorBalance,
        Grain = sections.HasFlag(DevelopSections.Look) ? other.Grain : Grain,
    };
}
