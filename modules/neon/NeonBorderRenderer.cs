using System.Windows.Media;
using WpfColor = System.Windows.Media.Color;

namespace LiquidNook.Modules.Neon;

internal sealed record LuxuryNeonPreset(
    string Id,
    string DisplayName,
    string Subtitle,
    WpfColor ColorA,
    WpfColor ColorB,
    double FilamentOpacity = 0.11);

/// <summary>
/// GPU-accelerated Neon Rope Light configuration, hyper-saturated Dual-Tone palettes,
/// monitor-edge strip geometry builder, and HLSL shader constant generator.
/// Actual per-pixel SDF + analytical Gaussian blur + 3-tier Additive HDR neon rendering
/// runs entirely on the GPU via Direct3D 11 + HLSL Pixel Shader + DirectComposition (<see cref="NeonGpuDevice"/>).
/// </summary>
internal sealed class NeonBorderRenderer
{
    public const double MinCoreThicknessPx = 2.0;
    public const double MaxCoreThicknessPx = 6.0;
    public const double DefaultCoreThicknessPx = 3.5;

    public const double MinGlowSpreadPx = 12.0;
    public const double MaxGlowSpreadPx = 40.0;
    public const double DefaultGlowSpreadPx = 24.0;
    public const double MaxEffectiveGlowSpreadPx = 52.0; // Bass-breathing headroom for MusicReactive

    public const double DefaultInnerCornerRadiusPx = 12.0;

    // Unified System Monitor Liquid Glass Dual-Tone presets:
    // - OceanBlue matches CPU ring (#22D3EE <-> #60A5FA)
    // - CyberViolet matches RAM ring (#A855F7 <-> #F472B6)
    // - RedMoon matches RAM fuchsia-rose accent (#F43F7E <-> #E879F9)
    public static readonly LuxuryNeonPreset[] LuxuryPresets =
    [
        new("RedMoon",       "Red Moon",       "Hồng Ruby ↔ Tím Fuchsia",   Rgb(0xF4, 0x3F, 0x7E), Rgb(0xE8, 0x79, 0xF9), 0.11),
        new("OceanBlue",     "Ocean Blue",     "CPU Cyan ↔ Xanh Bầu Trời",  Rgb(0x22, 0xD3, 0xEE), Rgb(0x60, 0xA5, 0xFA), 0.11),
        new("EmeraldNight",  "Emerald Night",  "Ngọc Lam ↔ Lục Bảo Sáng",   Rgb(0x2D, 0xD4, 0xBF), Rgb(0x34, 0xD3, 0x99), 0.11),
        new("ChampagneGold", "Champagne Gold", "Vàng Nắng ↔ Hổ Phách Sáng", Rgb(0xFD, 0xE0, 0x47), Rgb(0xFB, 0x92, 0x3C), 0.11),
        new("CyberViolet",   "Cyber Violet",   "RAM Tím ↔ Hồng Sáng",       Rgb(0xA8, 0x55, 0xF7), Rgb(0xF4, 0x72, 0xB6), 0.11),
        new("GlacierWhite",  "Glacier White",  "Kính Băng ↔ Xanh Tuyết",    Rgb(0xE0, 0xF2, 0xFE), Rgb(0x38, 0xBD, 0xF8), 0.09)
    ];

    // Kept for FocusLED 20-bar Taskbar music visualizer compatibility
    private static readonly (byte R, byte G, byte B)[] TaskbarNeonStops =
    [
        (0, 245, 255),
        (0, 115, 255),
        (125, 45, 255),
        (255, 0, 155),
        (255, 58, 92),
        (255, 162, 0),
        (0, 255, 168),
    ];

    private static WpfColor Rgb(byte r, byte g, byte b) => WpfColor.FromRgb(r, g, b);

    public static LuxuryNeonPreset GetPreset(string? id)
    {
        if (!string.IsNullOrWhiteSpace(id))
        {
            foreach (var p in LuxuryPresets)
            {
                if (string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase))
                    return p;
            }
        }
        return LuxuryPresets[1]; // OceanBlue default
    }

    public static (WpfColor ColorA, WpfColor ColorB, double FilamentOpacity) SampleLuxuryCycle(double cyclePos)
    {
        int n = LuxuryPresets.Length;
        double wrapped = ((cyclePos % n) + n) % n;
        int i0 = (int)Math.Floor(wrapped) % n;
        int i1 = (i0 + 1) % n;
        double frac = wrapped - Math.Floor(wrapped);
        double s = 0.5 - 0.5 * Math.Cos(frac * Math.PI);

        var p0 = LuxuryPresets[i0];
        var p1 = LuxuryPresets[i1];

        return (
            LerpColor(p0.ColorA, p1.ColorA, s),
            LerpColor(p0.ColorB, p1.ColorB, s),
            p0.FilamentOpacity + (p1.FilamentOpacity - p0.FilamentOpacity) * s);
    }

    /// <summary>
    /// Computes the physical pixel depth required for each monitor edge strip so the entire
    /// 3-tier Neon Glow (including 40-55px Ambient Spill + 24-32px blur) fades smoothly to zero
    /// without clipping or visible strip seams.
    /// </summary>
    public static int ComputeRequiredStripDepth(
        double maxCoreThicknessPx,
        double maxGlowSpreadPx,
        double innerCornerRadiusPx,
        int monW,
        int monH,
        double dpiScale = 1.0)
    {
        double dpi = Math.Clamp(dpiScale, 1.0, 3.0);
        double core = Math.Clamp(maxCoreThicknessPx, MinCoreThicknessPx, MaxCoreThicknessPx + 0.5) * dpi;
        double spread = Math.Clamp(maxGlowSpreadPx, MinGlowSpreadPx, MaxEffectiveGlowSpreadPx);
        double cornerR = Math.Clamp(innerCornerRadiusPx, 0.0, 24.0) * dpi;

        double uSpread = Math.Clamp((spread - 12.0) / 28.0, 0.0, 1.0);
        double bassExtra = Math.Max(0.0, (spread - 40.0) / 16.0);
        double sScale = (0.70 + 0.60 * uSpread) * (1.0 + bassExtra * 0.25) * dpi;

        double ambHalfW = 19.0 * sScale;
        double ambSigma = 22.0 * sScale;

        double neededReach = core + Math.Max(cornerR + 12.0 * dpi, ambHalfW + 2.45 * ambSigma);
        int maxAllowed = Math.Max(32, Math.Min((int)Math.Ceiling(136.0 * dpi), Math.Min(monW / 4, monH / 4)));
        return Math.Clamp((int)Math.Ceiling(neededReach), Math.Min((int)Math.Ceiling(64.0 * dpi), maxAllowed), maxAllowed);
    }

    /// <summary>
    /// Creates 4 non-overlapping 1:1 physical-pixel DirectComposition GPU overlay strips flush against
    /// full monitor Bounds (rcMonitor, Per-Monitor V2 DPI). Every strip evaluates the exact same
    /// monitor-space Rounded-Box SDF in HLSL so strip boundaries meet with 100% mathematical continuity.
    /// </summary>
    public static List<NeonGpuStrip> CreateGpuStripsForMonitor(
        NeonGpuDevice gpu,
        PhysRect mon,
        double maxCoreThicknessPx,
        double maxGlowSpreadPx,
        double innerCornerRadiusPx = DefaultInnerCornerRadiusPx,
        double dpiScale = 1.0)
    {
        int x = mon.Left;
        int y = mon.Top;
        int w = mon.Width;
        int h = mon.Height;
        if (w < 80 || h < 80 || !gpu.IsValid) return [];

        double dpi = Math.Clamp(dpiScale, 1.0, 3.0);
        int stripPx = ComputeRequiredStripDepth(maxCoreThicknessPx, maxGlowSpreadPx, innerCornerRadiusPx, w, h, dpi);
        int innerH = Math.Max(1, h - 2 * stripPx);

        var strips = new List<NeonGpuStrip>(4);

        var topStrip = new NeonGpuStrip(gpu, x, y, w, stripPx, w, h, 0, 0, stripPx, dpi);
        var bottomStrip = new NeonGpuStrip(gpu, x, y + h - stripPx, w, stripPx, w, h, 0, h - stripPx, stripPx, dpi);
        var leftStrip = new NeonGpuStrip(gpu, x, y + stripPx, stripPx, innerH, w, h, 0, stripPx, stripPx, dpi);
        var rightStrip = new NeonGpuStrip(gpu, x + w - stripPx, y + stripPx, stripPx, innerH, w, h, w - stripPx, stripPx, stripPx, dpi);

        if (topStrip.IsValid && bottomStrip.IsValid && leftStrip.IsValid && rightStrip.IsValid)
        {
            strips.Add(topStrip);
            strips.Add(rightStrip);
            strips.Add(bottomStrip);
            strips.Add(leftStrip);
        }
        else
        {
            topStrip.Dispose();
            bottomStrip.Dispose();
            leftStrip.Dispose();
            rightStrip.Dispose();
        }

        return strips;
    }

    /// <summary>
    /// Builds the 96-byte HLSL constant buffer and executes one GPU draw+present pass for the strip.
    /// </summary>
    public int RenderAndPresentGpuStrip(
        NeonGpuDevice gpu,
        NeonGpuStrip strip,
        double coreThicknessPx,
        double glowSpreadPx,
        double innerCornerRadiusPx,
        WpfColor colorA,
        WpfColor colorB,
        double gradientPhase,
        double coreIntensity,
        double haloIntensity,
        double coreTintRatio,
        double globalOpacity)
    {
        if (!gpu.IsValid || !strip.IsValid) return unchecked((int)0x80004005);

        double dpi = strip.DpiScale;
        double corePhys = Math.Clamp(coreThicknessPx, MinCoreThicknessPx, MaxCoreThicknessPx + 0.5) * dpi;
        double spreadPhys = Math.Clamp(glowSpreadPx, MinGlowSpreadPx, MaxEffectiveGlowSpreadPx) * dpi;
        double maxSafeR = Math.Max(0.0, Math.Min(strip.StripDepth - corePhys - 2.0 * dpi, Math.Min(strip.MonitorW, strip.MonitorH) * 0.25));
        double cornerRPhys = Math.Clamp(innerCornerRadiusPx * dpi, 0.0, Math.Min(24.0 * dpi, maxSafeR));

        double gradAngle = gradientPhase * Math.PI * 2.0;
        bool isSingle = colorA.R == colorB.R && colorA.G == colorB.G && colorA.B == colorB.B;

        var constants = new NeonShaderConstants
        {
            MonW = strip.MonitorW,
            MonH = strip.MonitorH,
            StripOriginX = strip.OriginInMonitorX,
            StripOriginY = strip.OriginInMonitorY,

            StripDepth = strip.StripDepth,
            TubeInset = (float)corePhys,
            CornerRadius = (float)cornerRPhys,
            CoreHalfW = (float)(corePhys * 0.5),

            GlowSpread = (float)spreadPhys,
            CoreIntensity = (float)Math.Clamp(coreIntensity, 0.0, 1.35),
            HaloIntensity = (float)Math.Clamp(haloIntensity, 0.0, 1.45),
            GlobalOpacity = (float)Math.Clamp(globalOpacity, 0.0, 1.0),

            ColorAR = colorA.R * (1f / 255f),
            ColorAG = colorA.G * (1f / 255f),
            ColorAB = colorA.B * (1f / 255f),
            GradDirX = (float)Math.Cos(gradAngle),

            ColorBR = colorB.R * (1f / 255f),
            ColorBG = colorB.G * (1f / 255f),
            ColorBB = colorB.B * (1f / 255f),
            GradDirY = (float)Math.Sin(gradAngle),

            CoreTint = (float)Math.Clamp(coreTintRatio, 0.06, 0.16),
            IsSingleColor = isSingle ? 1f : 0f,
            DpiScale = (float)dpi,
            Pad1 = 0f
        };

        return strip.RenderAndPresent(gpu, in constants);
    }

    private static WpfColor LerpColor(WpfColor a, WpfColor b, double t) =>
        WpfColor.FromRgb(
            (byte)Math.Round(a.R + (b.R - a.R) * t),
            (byte)Math.Round(a.G + (b.G - a.G) * t),
            (byte)Math.Round(a.B + (b.B - a.B) * t));

    // =========================================================================
    // Shared helpers reused by NeonTaskbarVisualizer (FocusLED 20-bar spectrum)
    // =========================================================================
    internal static (byte R, byte G, byte B) SampleNeonRgb(double t)
    {
        int n = TaskbarNeonStops.Length;
        double wrapped = ((t % 1.0) + 1.0) % 1.0;
        double pos = wrapped * n;
        int idx = (int)pos % n;
        int nxt = (idx + 1) % n;
        double frac = pos - Math.Floor(pos);
        double s = 0.5 - 0.5 * Math.Cos(frac * Math.PI);

        var (r1, g1, b1) = TaskbarNeonStops[idx];
        var (r2, g2, b2) = TaskbarNeonStops[nxt];
        return (
            (byte)(r1 + (r2 - r1) * s),
            (byte)(g1 + (g2 - g1) * s),
            (byte)(b1 + (b2 - b1) * s));
    }

    internal static float[] BuildGaussianKernel(double sigma)
    {
        int radius = Math.Max(1, (int)Math.Ceiling(sigma * 2.5));
        var kernel = new float[radius * 2 + 1];
        double sum = 0.0;
        double invTwoSigmaSq = 1.0 / (2.0 * sigma * sigma);

        for (int i = -radius; i <= radius; i++)
        {
            double val = Math.Exp(-(i * i) * invTwoSigmaSq);
            kernel[i + radius] = (float)val;
            sum += val;
        }

        float invSum = (float)(1.0 / sum);
        for (int i = 0; i < kernel.Length; i++)
            kernel[i] *= invSum;

        return kernel;
    }

    internal static void GaussianBlurSeparable(
        byte[] src, byte[] tmp, byte[] dst, int w, int h, float[] kernel)
    {
        int radius = kernel.Length / 2;
        int maxX = w - 1;
        int maxY = h - 1;

        for (int y = 0; y < h; y++)
        {
            int row = y * w * 4;
            for (int x = 0; x < w; x++)
            {
                float b = 0, g = 0, r = 0, a = 0;
                for (int k = -radius; k <= radius; k++)
                {
                    int sx = x + k;
                    if (sx < 0) sx = 0;
                    else if (sx > maxX) sx = maxX;

                    float wt = kernel[k + radius];
                    int sIdx = row + sx * 4;
                    b += src[sIdx] * wt;
                    g += src[sIdx + 1] * wt;
                    r += src[sIdx + 2] * wt;
                    a += src[sIdx + 3] * wt;
                }

                int dIdx = row + x * 4;
                tmp[dIdx] = (byte)Math.Clamp((int)(b + 0.5f), 0, 255);
                tmp[dIdx + 1] = (byte)Math.Clamp((int)(g + 0.5f), 0, 255);
                tmp[dIdx + 2] = (byte)Math.Clamp((int)(r + 0.5f), 0, 255);
                tmp[dIdx + 3] = (byte)Math.Clamp((int)(a + 0.5f), 0, 255);
            }
        }

        for (int y = 0; y < h; y++)
        {
            int dstRow = y * w * 4;
            for (int x = 0; x < w; x++)
            {
                float b = 0, g = 0, r = 0, a = 0;
                int xOff = x * 4;
                for (int k = -radius; k <= radius; k++)
                {
                    int sy = y + k;
                    if (sy < 0) sy = 0;
                    else if (sy > maxY) sy = maxY;

                    float wt = kernel[k + radius];
                    int sIdx = sy * w * 4 + xOff;
                    b += tmp[sIdx] * wt;
                    g += tmp[sIdx + 1] * wt;
                    r += tmp[sIdx + 2] * wt;
                    a += tmp[sIdx + 3] * wt;
                }

                int dIdx = dstRow + xOff;
                int ab = Math.Clamp((int)(a + 0.5f), 0, 255);
                dst[dIdx] = (byte)Math.Min(ab, Math.Clamp((int)(b + 0.5f), 0, 255));
                dst[dIdx + 1] = (byte)Math.Min(ab, Math.Clamp((int)(g + 0.5f), 0, 255));
                dst[dIdx + 2] = (byte)Math.Min(ab, Math.Clamp((int)(r + 0.5f), 0, 255));
                dst[dIdx + 3] = (byte)ab;
            }
        }
    }

    public static WpfColor ParseHexColor(string hex)
    {
        try
        {
            if (ColorConverter.ConvertFromString(hex) is WpfColor c)
                return c;
        }
        catch { }
        return WpfColor.FromRgb(0x00, 0xF0, 0xFF);
    }
}
