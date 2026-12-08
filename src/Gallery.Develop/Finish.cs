namespace Gallery.Develop;

/// <summary>
/// The last colour steps, on the rendered 8-bit colours after the film look (see docs/raw-editor.md, "After the film
/// look"): colour balance, then curves. A film look moves the levels and the colours, so these correct what it gives.
/// Both are tables built once per change of settings, so each costs a few operations per pixel.
/// </summary>
public static class Finish
{
    /// <summary>How far a slider at 100 moves a channel (in 0..1) where its tonal range has full weight.</summary>
    public const float MaxShift = 0.2f;

    /// <summary>Luma weights in 1/256: the same as the histogram's (Rec. 709 on display values).</summary>
    private const int LumaR = 54, LumaG = 183, LumaB = 19;

    /// <summary>
    /// How much each tonal range applies at a brightness of 0..1. Shadows fade out between 0.15 and 0.45, highlights fade
    /// in between 0.55 and 0.85, and midtones take the rest, so the three always add up to 1: the same setting in every
    /// range moves the whole picture evenly.
    /// </summary>
    public static (float Shadows, float Midtones, float Highlights) Weights(float y)
    {
        var shadows = 1 - SmoothStep(0.15f, 0.45f, y);
        var highlights = SmoothStep(0.55f, 0.85f, y);
        return (shadows, 1 - shadows - highlights, highlights);
    }

    private static float SmoothStep(float a, float b, float x)
    {
        var t = Math.Clamp((x - a) / (b - a), 0, 1);
        return t * t * (3 - 2 * t);
    }

    /// <summary>
    /// The colour balance as a table: for each luma 0..255, the change of red, green and blue in 8-bit levels. With
    /// luminosity preserved, the change leaves luma as it is. Null when the balance changes nothing.
    /// </summary>
    public static float[]? Balance(ColorBalanceSettings? balance)
    {
        if (balance is null || balance.IsIdentity) return null;
        var table = new float[256 * 3];
        for (var y = 0; y < 256; y++)
        {
            var (s, m, h) = Weights(y / 255f);
            var shift = new float[3];
            for (var c = 0; c < 3; c++)
            {
                double Of(BalanceRange r) => c == 0 ? r.Red : c == 1 ? r.Green : r.Blue;
                shift[c] = (float)(s * Of(balance.Shadows) + m * Of(balance.Midtones) + h * Of(balance.Highlights)) / 100 * MaxShift * 255;
            }
            if (balance.PreserveLuminosity)
            {
                var luma = (LumaR * shift[0] + LumaG * shift[1] + LumaB * shift[2]) / 256f;
                for (var c = 0; c < 3; c++) shift[c] -= luma;
            }
            for (var c = 0; c < 3; c++) table[3 * y + c] = shift[c];
        }
        return table;
    }

    /// <summary>
    /// One colour through a <see cref="Balance"/> table. With luminosity preserved, a colour that would leave the 0..255
    /// range moves toward its own luma just far enough to fit, keeping its brightness and hue (so black and white stay
    /// as they are); otherwise each channel is clipped.
    /// </summary>
    internal static unsafe void ApplyBalance(float* table, bool preserve, ref byte r, ref byte g, ref byte b)
    {
        var sum = LumaR * r + LumaG * g + LumaB * b;
        var d = table + 3 * (sum >> 8);
        float fr = r + d[0], fg = g + d[1], fb = b + d[2];
        if (preserve)
        {
            var y = sum / 256f;
            var t = 1f;
            Fit(fr, y, ref t); Fit(fg, y, ref t); Fit(fb, y, ref t);
            if (t < 1) { fr = y + (fr - y) * t; fg = y + (fg - y) * t; fb = y + (fb - y) * t; }
        }
        r = ToByte(fr); g = ToByte(fg); b = ToByte(fb);
    }

    private static void Fit(float v, float y, ref float t)
    {
        if (v > 255) t = MathF.Min(t, (255 - y) / (v - y));
        else if (v < 0) t = MathF.Min(t, y / (y - v));
    }

    private static byte ToByte(float v) => (byte)(v <= 0 ? 0 : v >= 255 ? 255 : v + 0.5f);

    /// <summary>
    /// The curves as one table of 3 × 256 levels (red, then green, then blue): the RGB curve, then the channel's own.
    /// Null when the curves are straight lines.
    /// </summary>
    public static byte[]? Curves(CurveSettings? curves)
    {
        if (curves is null || curves.IsIdentity) return null;
        var rgb = ToneCurve.Spline(curves.Rgb);
        float[][] channel = [ToneCurve.Spline(curves.Red), ToneCurve.Spline(curves.Green), ToneCurve.Spline(curves.Blue)];
        var table = new byte[3 * 256];
        for (var i = 0; i < 256; i++)
        {
            var y = ToneCurve.Lookup(rgb, i / 255.0);
            for (var c = 0; c < 3; c++) table[c * 256 + i] = (byte)Math.Clamp(Math.Round(ToneCurve.Lookup(channel[c], y) * 255), 0, 255);
        }
        return table;
    }
}
