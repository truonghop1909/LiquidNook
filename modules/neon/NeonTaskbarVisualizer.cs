using WpfColor = System.Windows.Media.Color;

namespace LiquidNook.Modules.Neon;

/// <summary>
/// Ported directly from FocusLED/music_visualizer.py (TaskbarVisualizerEngine):
/// Renders 20 glowing neon spectrum bars + smooth falling peak-hold caps over the leftmost monitor's Taskbar
/// (between the Weather widget and Start button) using a single Per-Monitor V2 click-through LayeredStrip.
/// Zero per-frame GC allocations, gentle dim ambient base when silent, and immediate disposal when inactive.
/// </summary>
internal sealed class NeonTaskbarVisualizer : IDisposable
{
    private const int NumBars = WasapiLoopbackAnalyzer.BandCount; // 20 bars (exact FocusLED layout)
    private const double GlowSigma = 2.2; // Exact ImageFilter.GaussianBlur(radius=2.2) from music_visualizer.py

    private readonly float[] _raw = new float[NumBars];
    private readonly float[] _smooth = new float[NumBars];
    private readonly float[] _peaks = new float[NumBars];
    private readonly float[] _peakVel = new float[NumBars];
    private readonly float[] _glowKernel;

    private LayeredStrip? _strip;
    private int _lastOffsetX = int.MinValue;
    private int _lastWidth = int.MinValue;
    private string _lastTaskbarSig = string.Empty;
    private double _ambientDimBlend;
    private bool _disposed;

    internal LayeredStrip? Strip => _strip;
    public bool IsCreated => _strip is { IsValid: true };

    public NeonTaskbarVisualizer()
    {
        _glowKernel = NeonBorderRenderer.BuildGaussianKernel(GlowSigma);
    }

    public void EnsureWindow(int offsetX, int width, bool forceRebuild = false)
    {
        if (_disposed) return;

        if (!LayeredStrip.TryGetLeftmostMonitorTaskbar(out int monX, out int monY, out int monW, out int monH, out int tbH))
            return;

        int clampedOffsetX = Math.Clamp(offsetX, 0, Math.Max(0, monW - 80));
        int clampedWidth = Math.Clamp(width, 80, Math.Max(80, monW - clampedOffsetX));
        int height = Math.Max(24, tbH);

        string sig = $"{monX},{monY},{monW}x{monH},tb={height}";
        if (!forceRebuild
            && _strip is { IsValid: true }
            && sig == _lastTaskbarSig
            && clampedOffsetX == _lastOffsetX
            && clampedWidth == _lastWidth)
        {
            return;
        }

        DisposeStrip();

        _lastTaskbarSig = sig;
        _lastOffsetX = clampedOffsetX;
        _lastWidth = clampedWidth;

        int wx = monX + clampedOffsetX;
        int wy = monY + monH - height;
        var fullRect = new IntRect(0, 0, clampedWidth, height);

        _strip = new LayeredStrip(
            wx,
            wy,
            clampedWidth,
            height,
            clampedWidth,
            height,
            cornerRadiusScaled: 0,
            perimeterTotalLen: 1.0,
            renderBox: fullRect,
            preCrop: fullRect,
            resizeW: clampedWidth,
            resizeH: height,
            postCropX0: 0,
            postCropY0: 0);
    }

    public void SetVisible(bool visible)
    {
        _strip?.SetVisible(visible);
    }

    public void BringToTop()
    {
        _strip?.BringToTop();
    }

    public void ResetAnimationState()
    {
        Array.Clear(_raw, 0, _raw.Length);
        Array.Clear(_smooth, 0, _smooth.Length);
        Array.Clear(_peaks, 0, _peaks.Length);
        Array.Clear(_peakVel, 0, _peakVel.Length);
        _ambientDimBlend = 0.0;
    }

    /// <summary>
    /// Advances smoothing &amp; peak-hold physics (exact music_visualizer.py lines 294-367),
    /// renders the 20 glowing neon bars, and returns whether audio/peaks are currently active.
    /// </summary>
    public bool RenderFrame(
        WasapiLoopbackAnalyzer? audio,
        double dt,
        double sensitivity,
        double huePhase,
        bool useRgb,
        WpfColor fixedColor,
        double userOpacity,
        bool audioRecentlyActive)
    {
        if (_disposed || _strip is not { IsValid: true } strip)
            return false;

        if (audio is not null)
            audio.CopyBandLevels(_raw);
        else
            Array.Clear(_raw, 0, NumBars);

        float sens = (float)Math.Clamp(sensitivity, 0.3, 3.5);
        float fdt = (float)Math.Clamp(dt, 0.005, 0.12);
        float maxPeak = 0f;

        // Exact attack/decay & gravity peak-hold cap physics from FocusLED/music_visualizer.py
        for (int i = 0; i < NumBars; i++)
        {
            float target = Math.Clamp(_raw[i] * sens, 0f, 1f);
            if (target > _smooth[i])
                _smooth[i] = _smooth[i] * 0.35f + target * 0.65f;
            else
                _smooth[i] = Math.Max(0f, _smooth[i] - fdt * 2.4f);

            if (_smooth[i] >= _peaks[i])
            {
                _peaks[i] = _smooth[i];
                _peakVel[i] = 0f;
            }
            else
            {
                _peakVel[i] += fdt * 2.8f;
                _peaks[i] = Math.Max(0f, _peaks[i] - _peakVel[i] * fdt);
            }

            if (_peaks[i] > maxPeak)
                maxPeak = _peaks[i];
        }

        bool isActive = audioRecentlyActive || maxPeak > 0.02f;

        // Smoothly dim to gentle ambient glow when silent (0.28x opacity), bloom to 1.0x when music plays
        double targetBlend = isActive ? 1.0 : 0.0;
        _ambientDimBlend = targetBlend > _ambientDimBlend
            ? Math.Min(1.0, _ambientDimBlend + dt * 5.0)
            : Math.Max(0.0, _ambientDimBlend - dt * 1.4);

        double effectiveOpacity = Math.Clamp(userOpacity * (0.28 + 0.72 * _ambientDimBlend), 0.08, 1.0);
        byte globalAlpha = (byte)Math.Clamp((int)Math.Round(effectiveOpacity * 255.0), 16, 255);

        int w = strip.Width;
        int h = strip.Height;
        byte[] canvas = strip.CanvasBgra;
        Array.Clear(canvas, 0, w * h * 4);

        const int padX = 4;
        const int padTop = 5;
        const int padBot = 5;
        int usableW = Math.Max(20, w - 2 * padX);
        int usableH = Math.Max(10, h - padTop - padBot);
        double stepX = (double)usableW / NumBars;
        int barW = Math.Max(2, (int)(stepX * 0.64));

        for (int i = 0; i < NumBars; i++)
        {
            double frac = (double)i / Math.Max(1, NumBars - 1);
            byte r, g, b;
            if (useRgb)
            {
                (r, g, b) = NeonBorderRenderer.SampleNeonRgb((frac * 0.75 + huePhase) % 1.0);
            }
            else
            {
                r = fixedColor.R;
                g = fixedColor.G;
                b = fixedColor.B;
            }

            int x0 = (int)(padX + i * stepX + (stepX - barW) * 0.5);
            int x1 = Math.Min(w - 1, x0 + barW);
            int yBot = h - padBot;

            // Main LED bar (always retains sleek 2px base when silent, exact FocusLED look)
            float val = _smooth[i];
            int barH = Math.Max(2, (int)Math.Round(val * usableH));
            int yTop = Math.Max(padTop, yBot - barH);
            byte alpha = (byte)Math.Clamp((int)(85 + 170 * Math.Min(1.0, val * 1.25)), 0, 255);
            int rad = Math.Min(2, Math.Min(barW / 2, barH / 2));

            FillRoundedRectPremul(canvas, w, h, x0, yTop, x1, yBot, rad, b, g, r, alpha);

            // Falling peak-hold cap when audio is playing
            float pk = _peaks[i];
            if (pk > 0.08f)
            {
                int py = yBot - (int)Math.Round(pk * usableH);
                py = Math.Clamp(py, padTop + 1, yBot - 2);
                byte capB = (byte)Math.Min(255, b + 90);
                byte capG = (byte)Math.Min(255, g + 90);
                byte capR = (byte)Math.Min(255, r + 90);
                FillRectPremul(canvas, w, h, x0, py - 1, x1, py, capB, capG, capR, 235);
            }
        }

        // Exact FocusLED glow: pm -> GaussianBlur(2.2) -> lighter(glow, pm)
        NeonBorderRenderer.GaussianBlurSeparable(canvas, strip.BlurTmpBgra, strip.HaloBgra, w, h, _glowKernel);

        byte[] halo = strip.HaloBgra;
        byte[] output = strip.OutputBgra;
        int totalBytes = w * h * 4;
        for (int k = 0; k < totalBytes; k++)
        {
            byte hv = halo[k];
            byte cv = canvas[k];
            output[k] = hv >= cv ? hv : cv;
        }

        strip.Present(output, globalAlpha);
        return isActive || _ambientDimBlend > 0.01;
    }

    private static void FillRectPremul(
        byte[] buf, int w, int h,
        int x0, int y0, int x1, int y1,
        byte b, byte g, byte r, byte a)
    {
        int sx0 = Math.Clamp(x0, 0, w - 1);
        int sx1 = Math.Clamp(x1, 0, w - 1);
        int sy0 = Math.Clamp(y0, 0, h - 1);
        int sy1 = Math.Clamp(y1, 0, h - 1);

        byte pb = (byte)((b * a + 127) / 255);
        byte pg = (byte)((g * a + 127) / 255);
        byte pr = (byte)((r * a + 127) / 255);

        for (int y = sy0; y <= sy1; y++)
        {
            int row = y * w * 4;
            for (int x = sx0; x <= sx1; x++)
            {
                int idx = row + x * 4;
                buf[idx] = pb;
                buf[idx + 1] = pg;
                buf[idx + 2] = pr;
                buf[idx + 3] = a;
            }
        }
    }

    private static void FillRoundedRectPremul(
        byte[] buf, int w, int h,
        int x0, int y0, int x1, int y1,
        int rad,
        byte b, byte g, byte r, byte a)
    {
        if (rad <= 0)
        {
            FillRectPremul(buf, w, h, x0, y0, x1, y1, b, g, r, a);
            return;
        }

        int sx0 = Math.Clamp(x0, 0, w - 1);
        int sx1 = Math.Clamp(x1, 0, w - 1);
        int sy0 = Math.Clamp(y0, 0, h - 1);
        int sy1 = Math.Clamp(y1, 0, h - 1);
        float rf = rad;

        for (int y = sy0; y <= sy1; y++)
        {
            int row = y * w * 4;
            for (int x = sx0; x <= sx1; x++)
            {
                float cov = 1f;
                int dx = 0;
                int dy = 0;
                bool inCorner = false;

                if (x < x0 + rad && y < y0 + rad)
                {
                    dx = (x0 + rad) - x;
                    dy = (y0 + rad) - y;
                    inCorner = true;
                }
                else if (x > x1 - rad && y < y0 + rad)
                {
                    dx = x - (x1 - rad);
                    dy = (y0 + rad) - y;
                    inCorner = true;
                }
                else if (x < x0 + rad && y > y1 - rad)
                {
                    dx = (x0 + rad) - x;
                    dy = y - (y1 - rad);
                    inCorner = true;
                }
                else if (x > x1 - rad && y > y1 - rad)
                {
                    dx = x - (x1 - rad);
                    dy = y - (y1 - rad);
                    inCorner = true;
                }

                if (inCorner)
                {
                    float dist = MathF.Sqrt(dx * dx + dy * dy);
                    cov = Math.Clamp(rf + 0.5f - dist, 0f, 1f);
                    if (cov <= 0.001f) continue;
                }

                byte ea = (byte)Math.Clamp((int)Math.Round(a * cov), 0, 255);
                if (ea == 0) continue;

                int idx = row + x * 4;
                buf[idx] = (byte)((b * ea + 127) / 255);
                buf[idx + 1] = (byte)((g * ea + 127) / 255);
                buf[idx + 2] = (byte)((r * ea + 127) / 255);
                buf[idx + 3] = ea;
            }
        }
    }

    private void DisposeStrip()
    {
        if (_strip is not null)
        {
            _strip.Dispose();
            _strip = null;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        DisposeStrip();
    }
}
