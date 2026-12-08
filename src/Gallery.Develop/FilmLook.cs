namespace Gallery.Develop;

/// <summary>
/// Film looks taken from a sample photo (see docs/raw-editor.md, "Film look"). A look is a 17 × 17 × 17 table over the
/// rendered sRGB colours, applied after the tone tables and before sharpening, with trilinear interpolation. Tables are
/// stored in the settings, so a preview, an export and a recipe need nothing else: red changes fastest, then green, then
/// blue, three values per entry, each 0..65535 little-endian, base64-encoded.
/// <para>Two tables can be made from a sample. The statistical match (<see cref="Match"/>, here) takes only the sample's
/// black and white levels, overall colourfulness and the tint of its shadows, mid-tones and highlights: whatever the
/// subject, those are surely the look. The learned look comes from SA-LUT, an ONNX model run by the server or desktop app.
/// <see cref="LookSettings.Level"/> scales how far the picture moves; with both on, their changes add up.</para>
/// </summary>
public static class FilmLook
{
    public const int Size = 17;
    public const int Entries = Size * Size * Size;
    private const int Bytes = Entries * 3 * 2;

    /// <summary>The table as stored in <see cref="LookSettings"/>.</summary>
    public static string Encode(ReadOnlySpan<float> table)
    {
        if (table.Length != Entries * 3) throw new ArgumentException($"a look table has {Entries * 3} values");
        var bytes = new byte[Bytes];
        for (var i = 0; i < table.Length; i++)
        {
            var v = (ushort)Math.Round(Math.Clamp(float.IsFinite(table[i]) ? table[i] : 0, 0, 1) * 65535);
            bytes[2 * i] = (byte)v;
            bytes[2 * i + 1] = (byte)(v >> 8);
        }
        return Convert.ToBase64String(bytes);
    }

    /// <summary>The table's values in 0..1, or null when <paramref name="text"/> isn't one.</summary>
    public static float[]? Decode(string? text) => (float[]?)Table(text)?.Clone();

    /// <summary>True when <paramref name="text"/> is a table.</summary>
    public static bool IsTable(string? text) => Table(text) is not null;

    /// <summary>
    /// The last few tables decoded, so that the browser's editor, which is handed the settings again for every frame,
    /// decodes each table once. Shared and never changed: callers only read them.
    /// </summary>
    private static (string Text, float[] Table)[] _recent = [];

    private static float[]? Table(string? text)
    {
        if (string.IsNullOrEmpty(text) || text.Length != (Bytes + 2) / 3 * 4) return null;
        var recent = _recent;
        foreach (var (t, table) in recent)
            if (ReferenceEquals(t, text) || t == text) return table;
        var bytes = new byte[Bytes];
        if (!Convert.TryFromBase64String(text, bytes, out var n) || n != Bytes) return null;
        var values = new float[Entries * 3];
        for (var i = 0; i < values.Length; i++) values[i] = (bytes[2 * i] | bytes[2 * i + 1] << 8) / 65535f;
        _recent = [(text, values), .. recent.Take(3)];
        return values;
    }

    /// <summary>The table that leaves every colour as it is.</summary>
    public static float[] Identity()
    {
        var t = new float[Entries * 3];
        for (var b = 0; b < Size; b++)
            for (var g = 0; g < Size; g++)
                for (var r = 0; r < Size; r++)
                {
                    var i = ((b * Size + g) * Size + r) * 3;
                    t[i] = r / (Size - 1f); t[i + 1] = g / (Size - 1f); t[i + 2] = b / (Size - 1f);
                }
        return t;
    }

    /// <summary>
    /// What the renderer applies: each table's change from the identity, for those switched on, added up and scaled by the
    /// level, in 8-bit levels (0..255). Null when the look changes nothing.
    /// </summary>
    public static float[]? Combine(LookSettings? look)
    {
        if (look is null || look.IsIdentity) return null;
        var tables = new List<float[]>();
        if (look.Statistical && Table(look.StatisticalTable) is { } s) tables.Add(s);
        if (look.Learned && Table(look.LearnedTable) is { } l) tables.Add(l);
        if (tables.Count == 0) return null;
        var k = (float)(Math.Clamp(look.Level, 0, LookSettings.MaxLevel) / 100);
        var id = Identity();
        var grid = new float[id.Length];
        for (var i = 0; i < id.Length; i++)
        {
            var v = id[i];
            foreach (var t in tables) v += k * (t[i] - id[i]);
            grid[i] = Math.Clamp(v, 0, 1) * 255;
        }
        return grid;
    }

    /// <summary>One colour through a combined table (from <see cref="Combine"/>), trilinear between its entries.</summary>
    internal static unsafe void Apply(float* grid, ref byte r, ref byte g, ref byte b)
    {
        const float scale = (Size - 1) / 255f;
        float fr = r * scale, fg = g * scale, fb = b * scale;
        int r0 = Math.Min(Size - 2, (int)fr), g0 = Math.Min(Size - 2, (int)fg), b0 = Math.Min(Size - 2, (int)fb);
        float dr = fr - r0, dg = fg - g0, db = fb - b0;
        var p = grid + ((b0 * Size + g0) * Size + r0) * 3;
        const int R = 3, G = Size * 3, B = Size * Size * 3;
        float w000 = (1 - dr) * (1 - dg) * (1 - db), w100 = dr * (1 - dg) * (1 - db), w010 = (1 - dr) * dg * (1 - db), w110 = dr * dg * (1 - db);
        float w001 = (1 - dr) * (1 - dg) * db, w101 = dr * (1 - dg) * db, w011 = (1 - dr) * dg * db, w111 = dr * dg * db;
        for (var c = 0; c < 3; c++)
        {
            var q = p + c;
            var v = w000 * q[0] + w100 * q[R] + w010 * q[G] + w110 * q[R + G] + w001 * q[B] + w101 * q[R + B] + w011 * q[G + B] + w111 * q[R + G + B];
            var o = (byte)(v < 0 ? 0 : v > 255 ? 255 : v + 0.5f);
            if (c == 0) r = o; else if (c == 1) g = o; else b = o;
        }
    }

    /// <summary>
    /// The statistical match: a table from a sample photo's 8-bit sRGB pixels (3 bytes each). Only what is surely the look
    /// is taken, since the rest of the sample's colours are its subject: where its black and white sit, how colourful it
    /// is, and the tint of its near-neutral colours in five bands from shadows to highlights. The photo keeps its own white
    /// balance, with the sample's tint added on top.
    /// </summary>
    public static float[] Match(ReadOnlySpan<byte> rgb)
    {
        var pixels = rgb.Length / 3;
        if (pixels == 0) throw new ArgumentException("the sample has no pixels");
        var step = Math.Max(1, (int)Math.Sqrt(pixels / 250_000.0));
        var lab = new List<(float L, float A, float B)>(pixels / (step * step) + 1);
        for (var i = 0; i < pixels; i += step) lab.Add(Oklab.FromSrgb(rgb[3 * i], rgb[3 * i + 1], rgb[3 * i + 2]));
        var look = Learn(lab);
        var table = new float[Entries * 3];
        Parallel.For(0, Size, b =>
        {
            for (var g = 0; g < Size; g++)
                for (var r = 0; r < Size; r++)
                {
                    var (or, og, ob) = look.Apply(r / (Size - 1f), g / (Size - 1f), b / (Size - 1f));
                    var i = ((b * Size + g) * Size + r) * 3;
                    table[i] = or; table[i + 1] = og; table[i + 2] = ob;
                }
        });
        return table;
    }

    /// <summary>What the statistical match learnt from a sample (Oklab).</summary>
    internal sealed class Statistics
    {
        public const int Bands = 5;
        /// <summary>Where ordinary photos at the editor's defaults have their black and white (Oklab lightness).</summary>
        public const float Black = 0.11f, White = 0.955f;
        public float NewBlack, NewWhite, Saturation;
        public readonly (float A, float B)[] Casts = new (float, float)[Bands];
        private static readonly float[] Centres = Enumerable.Range(0, Bands).Select(i => 0.1f + 0.8f * i / (Bands - 1)).ToArray();

        public static float Weight(int band, float l) => MathF.Exp(-MathF.Pow((l - Centres[band]) / 0.14f, 2));

        public float Tone(float l)
        {
            var slope = (NewWhite - NewBlack) / (White - Black);
            var y = l <= Black ? NewBlack * l / Black : l >= White ? NewWhite + (l - White) * 0.3f : NewBlack + (l - Black) * slope;
            return Math.Clamp(y, 0, 1);
        }

        /// <summary>A colour in sRGB 0..1 through the look.</summary>
        public (float R, float G, float B) Apply(float r, float g, float b)
        {
            var (l, a, bb) = Oklab.FromLinear(ColorMath.SrgbToLinear(r), ColorMath.SrgbToLinear(g), ColorMath.SrgbToLinear(b));
            var nl = Tone(l);
            float sw = 0, ca = 0, cb = 0;
            for (var k = 0; k < Bands; k++)
            {
                var w = Weight(k, nl) + 1e-6f;
                sw += w; ca += w * Casts[k].A; cb += w * Casts[k].B;
            }
            return Oklab.ToSrgb(nl, Saturation * a + ca / sw, Saturation * bb + cb / sw);
        }
    }

    internal static Statistics Learn(List<(float L, float A, float B)> px)
    {
        var s = new Statistics();
        var ls = px.Select(p => p.L).ToArray();
        Array.Sort(ls);
        float Q(float[] sorted, double q) => sorted[(int)Math.Clamp(q * (sorted.Length - 1), 0, sorted.Length - 1)];
        // Black: the sample's darkest 0.1% shows how far the look lifts black (at most 0.15). White: a rolled-off shoulder
        // shows only when the brightest 1% pile up under a ceiling (within 0.02); otherwise white stays.
        float lo = Q(ls, 0.001), p99 = Q(ls, 0.99), hi = Q(ls, 0.999);
        s.NewBlack = Statistics.Black + Math.Clamp(lo - Statistics.Black, -0.04f, 0.15f);
        s.NewWhite = hi - p99 < 0.02f ? Math.Clamp(hi, 0.75f, Statistics.White) : Statistics.White;
        // Colourfulness: the sample's most colourful pixels (95th percentile of chroma) against ordinary photos' (about
        // 0.06), at half strength and limited, since a colourful subject isn't a colourful look.
        var chroma = px.Select(p => MathF.Sqrt(p.A * p.A + p.B * p.B)).ToArray();
        Array.Sort(chroma);
        s.Saturation = Math.Clamp(MathF.Sqrt(Q(chroma, 0.95) / 0.06f), 0.8f, 1.15f);
        // Tint per band: the average of the near-neutral colours (a coloured subject says nothing about the look); with
        // too few of them, a weak pull toward the band's average colour.
        for (var k = 0; k < Statistics.Bands; k++)
        {
            double sw = 0, ma = 0, mb = 0, nw = 0, na = 0, nb = 0;
            foreach (var p in px)
            {
                var w = Statistics.Weight(k, p.L);
                if (w < 1e-4) continue;
                sw += w; ma += w * p.A; mb += w * p.B;
                var neutral = w * Math.Exp(-Math.Pow(Math.Sqrt(p.A * p.A + p.B * p.B) / 0.04, 2));
                nw += neutral; na += neutral * p.A; nb += neutral * p.B;
            }
            if (sw < 1e-6) continue;
            s.Casts[k] = nw > sw * 0.02 ? ((float)(na / nw), (float)(nb / nw)) : ((float)(0.3 * ma / sw), (float)(0.3 * mb / sw));
        }
        return s;
    }
}

/// <summary>Oklab (Björn Ottosson), from and to sRGB.</summary>
internal static class Oklab
{
    private static readonly float[] Decode = Enumerable.Range(0, 256).Select(i => ColorMath.SrgbToLinear(i / 255f)).ToArray();

    public static (float L, float A, float B) FromSrgb(byte r, byte g, byte b) => FromLinear(Decode[r], Decode[g], Decode[b]);

    public static (float L, float A, float B) FromLinear(float r, float g, float b)
    {
        var l = MathF.Cbrt(0.4122214708f * r + 0.5363325363f * g + 0.0514459929f * b);
        var m = MathF.Cbrt(0.2119034982f * r + 0.6806995451f * g + 0.1073969566f * b);
        var s = MathF.Cbrt(0.0883024619f * r + 0.2817188376f * g + 0.6299787005f * b);
        return (0.2104542553f * l + 0.7936177850f * m - 0.0040720468f * s,
            1.9779984951f * l - 2.4285922050f * m + 0.4505937099f * s,
            0.0259040371f * l + 0.7827717662f * m - 0.8086757660f * s);
    }

    public static (float R, float G, float B) ToLinear(float l, float a, float b)
    {
        var x = l + 0.3963377774f * a + 0.2158037573f * b;
        var y = l - 0.1055613458f * a - 0.0638541728f * b;
        var z = l - 0.0894841775f * a - 1.2914855480f * b;
        x = x * x * x; y = y * y * y; z = z * z * z;
        return (4.0767416621f * x - 3.3077115913f * y + 0.2309699292f * z,
            -1.2684380046f * x + 2.6097574011f * y - 0.3413193965f * z,
            -0.0041960863f * x - 0.7034186147f * y + 1.7076147010f * z);
    }

    /// <summary>Back to sRGB 0..1. Colours sRGB cannot show lose chroma (lightness and hue kept) until they fit.</summary>
    public static (float R, float G, float B) ToSrgb(float l, float a, float b)
    {
        l = Math.Clamp(l, 0, 1);
        var k = 1f;
        for (var i = 0; i < 12; i++)
        {
            var (r, g, bb) = ToLinear(l, a * k, b * k);
            if (r >= -1e-4f && g >= -1e-4f && bb >= -1e-4f && r <= 1.0001f && g <= 1.0001f && bb <= 1.0001f) break;
            k *= 0.85f;
        }
        var (R, G, B) = ToLinear(l, a * k, b * k);
        return (Encode(R), Encode(G), Encode(B));
        static float Encode(float c) => ColorMath.LinearToSrgb(Math.Clamp(c, 0, 1));
    }
}
