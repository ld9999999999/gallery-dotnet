using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace Gallery.Develop;

/// <summary>
/// Film grain, the last step of a render, on the finished 8-bit picture (see docs/raw-editor.md, "Film grain"). As film
/// grain, and unlike noise added the same everywhere:
/// <list type="bullet">
/// <item>Each colour's grain follows its own value: strongest in the midtones, none at pure black or white. The tonal
/// ranges then scale it (the same ranges as <see cref="Finish.Weights"/>).</item>
/// <item>Most of the grain is one field shared by the three colours; a smaller part is each colour's own (film's dye
/// clouds), slightly larger.</item>
/// <item>A coarse field makes it uneven: patches of stronger grain next to finer ones.</item>
/// </list>
/// Each field is white noise blurred to the grain's size. The noise is a hash of the pixel's position in the picture
/// (for a 100% crop, its position in the full-size picture), so tiles fit together and a 100% view shows the same grain
/// as the export. A smaller copy gets grain made at its own size, with the size and strength that full-size grain
/// would have once shrunk to it.
/// </summary>
internal sealed class Grain
{
    /// <summary>Grain at the medium amount, in 8-bit levels: its standard deviation at value 0.5 in the midtones.</summary>
    public const float MediumLevels = 6;
    /// <summary>The colours' own grain is this much larger than the shared grain.</summary>
    private const float OwnSize = 1.3f;
    /// <summary>The coarse field that makes the grain uneven is this much larger than the grain.</summary>
    private const float CoarseSize = 4;
    /// <summary>Standard deviation of the noise before scaling: the sum of four bytes (0..255) has variance 4 × (256² − 1) / 12.</summary>
    private static readonly float NoiseScale = 1 / MathF.Sqrt(4 * (256f * 256f - 1) / 12);

    private const uint SharedSeed = 0x2F6B1C47, CoarseSeed = 0xA3D95E21;
    private static readonly uint[] OwnSeeds = [0x51C0FFEE, 0x7E4A9D03, 0xC61B3F85];

    private readonly float[] _fine, _own, _coarse;
    private readonly int _q;
    private readonly float _fineNorm, _ownNorm, _coarseNorm;
    private readonly float _shared, _alone, _rough, _roughNorm;
    private readonly int _ox, _oy;
    /// <summary>How much grain a colour value gets: (4u(1 − u))^0.75.</summary>
    private readonly float[] _byValue = new float[256];
    /// <summary>How much grain a brightness gets, from the tonal ranges, times the strength in levels.</summary>
    private readonly float[] _byLuma = new float[256];

    /// <summary>The grain for these settings at this picture's size, or null when there is none.</summary>
    public static Grain? For(GrainSettings? settings, LinearImage image)
    {
        if (settings is null || settings.IsOff) return null;
        var (f, unit) = Renderer.Scale(image);
        return new Grain(settings, f, unit, image.Header.CropX ?? 0, image.Header.CropY ?? 0);
    }

    /// <param name="f">Rendered pixels per full-size pixel.</param>
    /// <param name="unit">Rendered pixels per pixel of a 24-megapixel picture.</param>
    private Grain(GrainSettings s, double f, double unit, int ox, int oy)
    {
        (_ox, _oy) = (ox, oy);
        var size = (float)(s.Size * unit);
        (_fine, _fineNorm, var fineGain) = Field(size, (float)f);
        (_own, _ownNorm, var ownGain) = Field(size * OwnSize, (float)f);
        var chroma = (float)(s.Color / 100);
        _shared = MathF.Sqrt(1 - chroma) * fineGain;
        _alone = MathF.Sqrt(chroma) * ownGain;
        // Unevenness: the grain is multiplied by exp(a·c − a²) for a coarse field c, which keeps its strength on average.
        _rough = (float)(s.Roughness / 100 * 0.6);
        _roughNorm = _rough * _rough;
        // The coarse field is smooth, so it is made on a coarser grid (every q pixels) and blended between its points.
        var coarse = size * CoarseSize;
        _q = Math.Max(1, (int)coarse);
        _coarse = Kernel(coarse / _q);
        _coarseNorm = Norm(_coarse);
        for (var v = 0; v < 256; v++)
        {
            var u = v / 255f;
            _byValue[v] = MathF.Pow(MathF.Max(0, 4 * u * (1 - u)), 0.75f);
            var (sh, mid, hi) = Finish.Weights(u);
            _byLuma[v] = (float)(s.Amount / GrainSettings.Medium * MediumLevels * (sh * s.Shadows + mid * s.Midtones + hi * s.Highlights) / 100);
        }
    }

    /// <summary>
    /// A field's blur kernel and how to scale it, for grain <paramref name="sigma"/> rendered pixels wide at
    /// <paramref name="f"/> rendered pixels per full-size pixel. Full-size grain shrunk to this size is blurred by the
    /// shrinking (its pixels are averaged in boxes 1/f wide) and so weaker; the gain is how much weaker.
    /// </summary>
    private static (float[] Kernel, float Norm, float Gain) Field(float sigma, float f)
    {
        var k = Kernel(sigma);
        var full = sigma / f; // the same grain in full-size pixels
        var gain = f * MathF.Sqrt((1f / 12 + full * full) / (1f / 12 + sigma * sigma));
        return (k, Norm(k), MathF.Min(1, gain));
    }

    /// <summary>
    /// A blur kernel with standard deviation <paramref name="sigma"/>. Below 0.6 px a sampled Gaussian is too narrow,
    /// so three taps are set to have exactly that spread.
    /// </summary>
    private static float[] Kernel(float sigma)
    {
        if (sigma < 0.6f)
        {
            var a = sigma * sigma / 2;
            return [a, 1 - 2 * a, a];
        }
        var r = (int)MathF.Ceiling(3 * sigma);
        var k = new float[2 * r + 1];
        float total = 0;
        for (var i = -r; i <= r; i++) total += k[i + r] = MathF.Exp(-i * i / (2 * sigma * sigma));
        for (var i = 0; i < k.Length; i++) k[i] /= total;
        return k;
    }

    /// <summary>Scale that gives the blurred noise a standard deviation of 1: for a separable kernel it is 1 / Σk².</summary>
    private static float Norm(float[] k)
    {
        float sum = 0;
        foreach (var w in k) sum += w * w;
        return NoiseScale / sum;
    }

    /// <summary>Work space for one thread.</summary>
    public sealed class Scratch
    {
        public float[] Noise = [], Rows = [], Shared = [], Coarse = [];
        public float[][] Own = [[], [], []];

        public void Ensure(int noise, int rows, int pixels)
        {
            if (Noise.Length < noise) Noise = new float[noise];
            if (Rows.Length < rows) Rows = new float[rows];
            if (Shared.Length < pixels)
            {
                Shared = new float[pixels];
                Coarse = new float[pixels];
                Own = [new float[pixels], new float[pixels], new float[pixels]];
            }
        }
    }

    /// <summary>Adds grain to the region (x0, y0, w, h) of an RGBA picture <paramref name="width"/> pixels wide.</summary>
    public unsafe void Apply(Span<byte> rgba, int width, int x0, int y0, int w, int h, Scratch sc)
    {
        var rf = _fine.Length / 2;
        var r = Math.Max(rf, _own.Length / 2);
        int n = w * h, pad = (w + 2 * r) * (h + 2 * r);
        // The coarse grid: its points from just left of the region to just right of it, with the blur's margin.
        int ax = _ox + x0, ay = _oy + y0, rc = _coarse.Length / 2;
        int gx0 = ax / _q, gy0 = ay / _q, gw = (ax + w - 1) / _q - gx0 + 2, gh = (ay + h - 1) / _q - gy0 + 2;
        var coarsePad = (gw + 2 * rc) * (gh + 2 * rc);
        sc.Ensure(Math.Max(pad, coarsePad), Math.Max((h + 2 * r) * w, (gh + 2 * rc) * gw), Math.Max(n, gw * gh));
        Blurred(ax, ay, w, h, _fine, _fineNorm, SharedSeed, sc.Shared, sc);
        for (var c = 0; c < 3; c++) Blurred(ax, ay, w, h, _own, _ownNorm, OwnSeeds[c], sc.Own[c], sc);
        float[]? grid = null;
        if (_rough > 0)
        {
            // The grid holds the multiplier itself, so each pixel only blends four of them.
            Blurred(gx0, gy0, gw, gh, _coarse, _coarseNorm, CoarseSeed, sc.Coarse, sc);
            grid = sc.Coarse;
            for (var i = 0; i < gw * gh; i++) grid[i] = MathF.Exp(_rough * grid[i] - _roughNorm);
        }
        fixed (byte* image = rgba)
        fixed (float* shared = sc.Shared, own0 = sc.Own[0], own1 = sc.Own[1], own2 = sc.Own[2], byValue = _byValue, byLuma = _byLuma)
        {
            float s1 = _shared, s2 = _alone, invQ = 1f / _q;
            for (var y = 0; y < h; y++)
            {
                var row = image + ((y0 + y) * width + x0) * 4;
                // Rows of the coarse grid around this row, and how far between them it is.
                int gy = (ay + y) / _q - gy0;
                var fy = ((ay + y) % _q) * invQ;
                for (var x = 0; x < w; x++)
                {
                    var p = row + x * 4;
                    int br = p[0], bg = p[1], bb = p[2];
                    var level = byLuma[(54 * br + 183 * bg + 19 * bb) >> 8];
                    if (level == 0) continue;
                    var i = y * w + x;
                    if (grid is not null)
                    {
                        int gx = (ax + x) / _q - gx0;
                        var fx = ((ax + x) % _q) * invQ;
                        var g = gy * gw + gx;
                        var top = grid[g] + (grid[g + 1] - grid[g]) * fx;
                        var bottom = grid[g + gw] + (grid[g + gw + 1] - grid[g + gw]) * fx;
                        level *= top + (bottom - top) * fy;
                    }
                    var common = s1 * shared[i];
                    p[0] = Add(br, level * byValue[br] * (common + s2 * own0[i]));
                    p[1] = Add(bg, level * byValue[bg] * (common + s2 * own1[i]));
                    p[2] = Add(bb, level * byValue[bb] * (common + s2 * own2[i]));
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte Add(int v, float d)
    {
        var o = (int)MathF.Round(v + d);
        return (byte)(o < 0 ? 0 : o > 255 ? 255 : o);
    }

    /// <summary>
    /// One grain field for the w × h pixels from (ax, ay) in the picture: noise over the region and the kernel's margin,
    /// blurred along rows, then along columns, into <paramref name="dst"/> (scaled to a standard deviation of 1).
    /// </summary>
    private static unsafe void Blurred(int ax, int ay, int w, int h, float[] kernel, float norm, uint seed, float[] dst, Scratch sc)
    {
        var r = kernel.Length / 2;
        int pw = w + 2 * r, ph = h + 2 * r;
        var noise = sc.Noise;
        for (var y = 0; y < ph; y++)
        {
            var rowSeed = Mix((uint)(ay - r + y) + seed);
            var o = y * pw;
            var x = 0;
            // Four at a time, the same values as one at a time below.
            var seeds = Vector128.Create(rowSeed);
            var first = Vector128.Create((uint)(ax - r)) + Vector128.Create(0u, 1u, 2u, 3u);
            var bytes = Vector128.Create(255u);
            fixed (float* pn = noise)
                for (; x <= pw - 4; x += 4)
                {
                    var v = Mix((first + Vector128.Create((uint)x)) * Vector128.Create(0x9E3779B1u) ^ seeds);
                    var sum = (v & bytes) + (Vector128.ShiftRightLogical(v, 8) & bytes) + (Vector128.ShiftRightLogical(v, 16) & bytes) + Vector128.ShiftRightLogical(v, 24);
                    (Vector128.ConvertToSingle(sum.AsInt32()) - Vector128.Create(510f)).Store(pn + o + x);
                }
            for (; x < pw; x++)
            {
                var v = Mix((uint)(ax - r + x) * 0x9E3779B1u ^ rowSeed);
                noise[o + x] = (v & 255) + (v >> 8 & 255) + (v >> 16 & 255) + (v >> 24) - 510f;
            }
        }
        var rows = sc.Rows;
        fixed (float* pn = noise, pr = rows, pd = dst, pk = kernel)
        {
            // Along rows: each output column from the kernel's width of noise.
            for (var y = 0; y < ph; y++)
            {
                float* src = pn + y * pw, o = pr + y * w;
                var x = 0;
                for (; x <= w - 4; x += 4)
                {
                    var acc = Vector128<float>.Zero;
                    for (var i = 0; i < kernel.Length; i++) acc += Vector128.Create(pk[i]) * Vector128.Load(src + x + i);
                    acc.Store(o + x);
                }
                for (; x < w; x++)
                {
                    float acc = 0;
                    for (var i = 0; i < kernel.Length; i++) acc += pk[i] * src[x + i];
                    o[x] = acc;
                }
            }
            // Along columns, scaled.
            var scale = Vector128.Create(norm);
            for (var y = 0; y < h; y++)
            {
                var o = pd + y * w;
                var x = 0;
                for (; x <= w - 4; x += 4)
                {
                    var acc = Vector128<float>.Zero;
                    for (var i = 0; i < kernel.Length; i++) acc += Vector128.Create(pk[i]) * Vector128.Load(pr + (y + i) * w + x);
                    (acc * scale).Store(o + x);
                }
                for (; x < w; x++)
                {
                    float acc = 0;
                    for (var i = 0; i < kernel.Length; i++) acc += pk[i] * pr[(y + i) * w + x];
                    o[x] = acc * norm;
                }
            }
        }
    }

    /// <summary><see cref="Mix(uint)"/> on four values at once.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<uint> Mix(Vector128<uint> h)
    {
        h ^= Vector128.ShiftRightLogical(h, 16);
        h *= Vector128.Create(0x7FEB352Du);
        h ^= Vector128.ShiftRightLogical(h, 15);
        h *= Vector128.Create(0x846CA68Bu);
        h ^= Vector128.ShiftRightLogical(h, 16);
        return h;
    }

    /// <summary>A 32-bit integer hash (lowbias32, by Chris Wellons).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Mix(uint h)
    {
        h ^= h >> 16;
        h *= 0x7FEB352Du;
        h ^= h >> 15;
        h *= 0x846CA68Bu;
        h ^= h >> 16;
        return h;
    }
}
