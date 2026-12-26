using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace LiquidNook;

internal readonly record struct SpeciesSpriteFrame(ImageSource Bitmap, Rect DrawRect);

/// <summary>
/// GPU-fast, zero-tessellation sprite renderer for all 8 Liquid Glass Aquarium species.
/// Each enabled species pre-rasterizes 12 crisp supersampled transparent sprites once on first use
/// (eliminating per-frame Bezier tessellation stutter; unselected species consume 0 bytes of RAM).
/// </summary>
internal static class AquariumSpeciesRenderer
{
    public const int FrameCount = 12; // Smooth 12-frame fin wave cycle baked as lightweight GPU sprites

    private static readonly Dictionary<AquariumSpecies, SpeciesSpriteFrame[][]> Cache = [];
    private static readonly Dictionary<uint, SolidColorBrush> BrushPool = [];
    private static readonly Dictionary<(uint ColorKey, int ThicknessTenths), Pen> PenPool = [];

    private static readonly Brush EyeDark = FreezeBrush(Color.FromArgb(220, 15, 23, 42));
    private static readonly Brush EyeHighlight = FreezeBrush(Color.FromArgb(220, 255, 255, 255));
    private static readonly Brush EyeRingGold = FreezeBrush(Color.FromArgb(190, 253, 224, 71));
    private static readonly Pen SpecularWhitePen = FreezePen(Color.FromArgb(175, 255, 255, 255), 1.2);
    private static readonly Pen SpecularSoftPen = FreezePen(Color.FromArgb(135, 240, 249, 255), 0.95);

    /// <summary>
    /// Evicts cached frames for any species currently disabled by the user so unused artwork uses 0 RAM.
    /// </summary>
    public static void TrimUnusedSpecies(AquariumSpecies enabledMask)
    {
        if (Cache.Count == 0) return;
        List<AquariumSpecies>? toRemove = null;
        foreach (var key in Cache.Keys)
        {
            if ((enabledMask & key) == 0)
            {
                toRemove ??= [];
                toRemove.Add(key);
            }
        }
        if (toRemove is not null)
        {
            foreach (var key in toRemove) Cache.Remove(key);
        }
    }

    /// <summary>
    /// Releases all cached species frames and pooled brushes/pens when Aquarium Mode is turned off.
    /// </summary>
    public static void ClearCache()
    {
        Cache.Clear();
        BrushPool.Clear();
        PenPool.Clear();
    }

    public static int GetVariantCount(AquariumSpecies species) => species switch
    {
        AquariumSpecies.Koi => 3,
        AquariumSpecies.Betta => 3,
        AquariumSpecies.NeonTetra => 2,
        AquariumSpecies.Clownfish => 2,
        AquariumSpecies.Angelfish => 3,
        AquariumSpecies.MantaRay => 2,
        AquariumSpecies.GlassJellyfish => 3,
        AquariumSpecies.NeonGlass => 3,
        _ => 1
    };

    public static SpeciesSpriteFrame GetFrame(AquariumSpecies species, int variantIndex, int frameIndex)
    {
        if (!Cache.TryGetValue(species, out var variants))
        {
            variants = BakeSpeciesSprites(species);
            Cache[species] = variants;
            // Free temporary vector brush/pen pools right after rasterizing this species
            BrushPool.Clear();
            PenPool.Clear();
        }

        int v = ((variantIndex % variants.Length) + variants.Length) % variants.Length;
        int f = ((frameIndex % FrameCount) + FrameCount) % FrameCount;
        return variants[v][f];
    }

    private static SpeciesSpriteFrame[][] BakeSpeciesSprites(AquariumSpecies species)
    {
        int variants = GetVariantCount(species);
        var result = new SpeciesSpriteFrame[variants][];
        for (int v = 0; v < variants; v++)
        {
            result[v] = new SpeciesSpriteFrame[FrameCount];
            for (int f = 0; f < FrameCount; f++)
            {
                double phase = (f / (double)FrameCount) * Math.PI * 2.0;
                DrawingGroup vec = species switch
                {
                    AquariumSpecies.Koi => BakeKoi(v, phase),
                    AquariumSpecies.Betta => BakeBetta(v, phase),
                    AquariumSpecies.NeonTetra => BakeNeonTetra(v, phase),
                    AquariumSpecies.Clownfish => BakeClownfish(v, phase),
                    AquariumSpecies.Angelfish => BakeAngelfish(v, phase),
                    AquariumSpecies.MantaRay => BakeMantaRay(v, phase),
                    AquariumSpecies.GlassJellyfish => BakeJellyfish(v, phase),
                    _ => BakeNeonGlass(v, phase)
                };
                result[v][f] = RasterizeToSprite(vec);
            }
        }
        return result;
    }

    private static SpeciesSpriteFrame RasterizeToSprite(DrawingGroup vectorFrame)
    {
        Rect bounds = vectorFrame.Bounds;
        if (bounds.IsEmpty || bounds.Width < 2 || bounds.Height < 2)
            bounds = new Rect(-30, -20, 60, 40);

        const double pad = 4.0;
        double left = Math.Floor(bounds.Left - pad);
        double top = Math.Floor(bounds.Top - pad);
        double width = Math.Ceiling(bounds.Width + pad * 2.0);
        double height = Math.Ceiling(bounds.Height + pad * 2.0);
        Rect drawRect = new(left, top, width, height);

        // Native 1.0x crisp rasterization (96 DPI) -> razor sharp on GPU bilinear & minimal RAM (~2.8 MB for all 8 species)
        const double scale = 1.0;
        int pixW = Math.Max(4, (int)Math.Ceiling(width * scale));
        int pixH = Math.Max(4, (int)Math.Ceiling(height * scale));

        var dv = new DrawingVisual();
        using (DrawingContext dc = dv.RenderOpen())
        {
            dc.PushTransform(new TranslateTransform(-left, -top));
            dc.DrawDrawing(vectorFrame);
            dc.Pop();
        }

        var rtb = new RenderTargetBitmap(pixW, pixH, 96.0 * scale, 96.0 * scale, PixelFormats.Pbgra32);
        rtb.Render(dv);
        rtb.Freeze();
        return new SpeciesSpriteFrame(rtb, drawRect);
    }

    // -------------------------------------------------------------------------
    // 1. CÁ KOI (Top-down S-wave Kohaku / Sanke / Yamabuki Ogon)
    // -------------------------------------------------------------------------
    private static DrawingGroup BakeKoi(int variant, double phase)
    {
        (Color body, Color fin, Color spot1, Color? spot2, Color glow) = variant switch
        {
            0 => (Color.FromArgb(190, 248, 250, 252), Color.FromArgb(115, 226, 232, 240),
                  Color.FromArgb(205, 244, 78, 48), (Color?)null, Color.FromArgb(42, 255, 196, 178)), // Kohaku
            1 => (Color.FromArgb(190, 248, 250, 252), Color.FromArgb(112, 226, 232, 240),
                  Color.FromArgb(200, 239, 68, 48), (Color?)Color.FromArgb(185, 30, 41, 59), Color.FromArgb(40, 226, 232, 240)), // Sanke
            _ => (Color.FromArgb(186, 253, 212, 102), Color.FromArgb(112, 254, 240, 168),
                  Color.FromArgb(175, 245, 130, 32), (Color?)null, Color.FromArgb(44, 251, 191, 36)) // Ogon Gold
        };

        var bodyBrush = FreezeBrush(body);
        var finBrush = FreezeBrush(fin);
        var spot1Brush = FreezeBrush(spot1);
        var spot2Brush = spot2.HasValue ? FreezeBrush(spot2.Value) : null;
        var rimPen = FreezePen(Color.FromArgb(168, 255, 255, 255), 1.05);
        var glowPen = FreezePen(glow, 3.6);

        var g = new DrawingGroup();
        using (var dc = g.Open())
        {
            double w0 = Math.Sin(phase) * 1.2;
            double w1 = Math.Sin(phase - 0.7) * 2.8;
            double w2 = Math.Sin(phase - 1.45) * 5.6;
            double w3 = Math.Sin(phase - 2.2) * 9.0;
            double w4 = Math.Sin(phase - 2.95) * 13.5;
            double w5 = Math.Sin(phase - 3.65) * 18.0;
            double finSweep = Math.Sin(phase - 0.5) * 3.5;

            // Broad graceful pectoral fins
            var lFin = BuildStream(c =>
            {
                c.BeginFigure(new Point(11, -6.5 + w0), true, true);
                c.QuadraticBezierTo(new Point(3, -23 + finSweep), new Point(-12, -18 + finSweep), true, false);
                c.QuadraticBezierTo(new Point(-5, -9 + w1), new Point(-2, -6.5 + w1), true, false);
            });
            var rFin = BuildStream(c =>
            {
                c.BeginFigure(new Point(11, 6.5 + w0), true, true);
                c.QuadraticBezierTo(new Point(3, 23 + finSweep), new Point(-12, 18 + finSweep), true, false);
                c.QuadraticBezierTo(new Point(-5, 9 + w1), new Point(-2, 6.5 + w1), true, false);
            });
            dc.DrawGeometry(finBrush, rimPen, lFin);
            dc.DrawGeometry(finBrush, rimPen, rFin);

            // Flowing forked caudal tail
            var tail = BuildStream(c =>
            {
                c.BeginFigure(new Point(-27, w3), true, true);
                c.QuadraticBezierTo(new Point(-38, w4 - 9.5), new Point(-50, w5 - 13.5), true, false);
                c.QuadraticBezierTo(new Point(-41, w5), new Point(-50, w5 + 13.5), true, false);
                c.QuadraticBezierTo(new Point(-38, w4 + 9.5), new Point(-27, w3), true, false);
            });
            dc.DrawGeometry(finBrush, rimPen, tail);

            // Tapered S-wave Koi body
            var bodyGeo = BuildStream(c =>
            {
                var nose = new Point(25, w0);
                c.BeginFigure(nose, true, true);
                c.BezierTo(new Point(19, -9.8 + w0), new Point(6, -10.5 + w1), new Point(-7, -7.5 + w2), true, false);
                c.QuadraticBezierTo(new Point(-19, -3.5 + w3), new Point(-29, w3), true, false);
                c.QuadraticBezierTo(new Point(-19, 3.5 + w3), new Point(-7, 7.5 + w2), true, false);
                c.BezierTo(new Point(6, 10.5 + w1), new Point(19, 9.8 + w0), nose, true, false);
            });
            dc.DrawGeometry(null, glowPen, bodyGeo);
            dc.DrawGeometry(bodyBrush, rimPen, bodyGeo);

            // Kohaku / Sanke markings
            dc.DrawEllipse(spot1Brush, null, new Point(10, -1.6 + w0), 6.5, 4.3);
            dc.DrawEllipse(spot1Brush, null, new Point(-6, 1.8 + w2), 5.6, 3.4);
            if (spot2Brush is not null)
            {
                dc.DrawEllipse(spot2Brush, null, new Point(1, 3.2 + w1), 3.4, 2.3);
                dc.DrawEllipse(spot2Brush, null, new Point(-14, -1.2 + w2), 3.0, 2.0);
            }

            // Liquid Glass dorsal specular highlight
            var spine = BuildStream(c =>
            {
                c.BeginFigure(new Point(17, w0), false, false);
                c.QuadraticBezierTo(new Point(2, w1), new Point(-18, w2 * 0.85 + w3 * 0.15), true, false);
            });
            dc.DrawGeometry(null, SpecularWhitePen, spine);

            dc.DrawEllipse(EyeDark, null, new Point(18.5, -4.4 + w0), 1.4, 1.4);
            dc.DrawEllipse(EyeDark, null, new Point(18.5, 4.4 + w0), 1.4, 1.4);
        }
        g.Freeze();
        return g;
    }

    // -------------------------------------------------------------------------
    // 2. CÁ BETTA / CÁ XIÊM (Multi-layered translucent silk veil fins)
    // -------------------------------------------------------------------------
    private static DrawingGroup BakeBetta(int variant, double phase)
    {
        (Color body, Color veilInner, Color veilOuter, Color rim, Color glow) = variant switch
        {
            0 => (Color.FromArgb(185, 30, 64, 175), Color.FromArgb(128, 56, 189, 248),
                  Color.FromArgb(72, 125, 211, 252), Color.FromArgb(200, 186, 230, 253), Color.FromArgb(52, 56, 189, 248)), // Sapphire
            1 => (Color.FromArgb(180, 109, 40, 217), Color.FromArgb(125, 192, 132, 252),
                  Color.FromArgb(68, 232, 121, 249), Color.FromArgb(195, 245, 208, 254), Color.FromArgb(50, 168, 85, 247)), // Lavender
            _ => (Color.FromArgb(185, 159, 18, 57), Color.FromArgb(128, 244, 63, 94),
                  Color.FromArgb(70, 251, 113, 133), Color.FromArgb(195, 254, 205, 211), Color.FromArgb(50, 225, 29, 72)) // Wine Red
        };

        var bodyBrush = FreezeBrush(body);
        var veilOuterBrush = FreezeBrush(veilOuter);
        var veilInnerBrush = FreezeBrush(veilInner);
        var rimPen = FreezePen(rim, 1.0);
        var silkLinePen = FreezePen(Color.FromArgb(105, 255, 255, 255), 0.7);
        var glowPen = FreezePen(glow, 3.8);

        var g = new DrawingGroup();
        using (var dc = g.Open())
        {
            double w1 = Math.Sin(phase) * 2.2;
            double w2 = Math.Sin(phase - 0.85) * 5.2;
            double w3 = Math.Sin(phase - 1.7) * 9.5;
            double w4 = Math.Sin(phase - 2.5) * 14.5;
            double flare = 1.0 + Math.Sin(phase * 0.5) * 0.14;

            // Outer translucent flowing halfmoon silk veil
            var outerVeil = BuildStream(c =>
            {
                c.BeginFigure(new Point(-14, w2), true, true);
                c.BezierTo(
                    new Point(-26, w3 - 22 * flare),
                    new Point(-44, w4 - 28 * flare),
                    new Point(-52, w4 - 14 * flare), true, false);
                c.QuadraticBezierTo(new Point(-56, w4), new Point(-52, w4 + 14 * flare), true, false);
                c.BezierTo(
                    new Point(-44, w4 + 28 * flare),
                    new Point(-26, w3 + 22 * flare),
                    new Point(-14, w2), true, false);
            });
            dc.DrawGeometry(veilOuterBrush, rimPen, outerVeil);

            // Inner silk veil layer (richer color depth)
            var innerVeil = BuildStream(c =>
            {
                c.BeginFigure(new Point(-13, w2), true, true);
                c.QuadraticBezierTo(new Point(-28, w3 - 15 * flare), new Point(-42, w4 - 14 * flare), true, false);
                c.QuadraticBezierTo(new Point(-45, w4), new Point(-42, w4 + 14 * flare), true, false);
                c.QuadraticBezierTo(new Point(-28, w3 + 15 * flare), new Point(-13, w2), true, false);
            });
            dc.DrawGeometry(veilInnerBrush, null, innerVeil);

            // Delicate flowing silk rays
            dc.DrawLine(silkLinePen, new Point(-18, w2), new Point(-47, w4 - 12 * flare));
            dc.DrawLine(silkLinePen, new Point(-18, w2), new Point(-51, w4));
            dc.DrawLine(silkLinePen, new Point(-18, w2), new Point(-47, w4 + 12 * flare));

            // Flowing side silk fins
            var sideTop = BuildStream(c =>
            {
                c.BeginFigure(new Point(8, -4.5 + w1 * 0.4), true, true);
                c.QuadraticBezierTo(new Point(-4, -22 * flare + w2 * 0.6), new Point(-22, -16 * flare + w3 * 0.7), true, false);
                c.QuadraticBezierTo(new Point(-10, -6 + w2 * 0.5), new Point(-2, -4.5 + w1 * 0.5), true, false);
            });
            var sideBot = BuildStream(c =>
            {
                c.BeginFigure(new Point(8, 4.5 + w1 * 0.4), true, true);
                c.QuadraticBezierTo(new Point(-4, 22 * flare + w2 * 0.6), new Point(-22, 16 * flare + w3 * 0.7), true, false);
                c.QuadraticBezierTo(new Point(-10, 6 + w2 * 0.5), new Point(-2, 4.5 + w1 * 0.5), true, false);
            });
            dc.DrawGeometry(veilInnerBrush, rimPen, sideTop);
            dc.DrawGeometry(veilInnerBrush, rimPen, sideBot);

            // Slender Betta body
            var bodyGeo = BuildStream(c =>
            {
                var nose = new Point(20, w1 * 0.3);
                c.BeginFigure(nose, true, true);
                c.BezierTo(new Point(13, -6.4 + w1 * 0.4), new Point(-2, -6.2 + w1), new Point(-18, w2), true, false);
                c.BezierTo(new Point(-2, 6.2 + w1), new Point(13, 6.4 + w1 * 0.4), nose, true, false);
            });
            dc.DrawGeometry(null, glowPen, bodyGeo);
            dc.DrawGeometry(bodyBrush, rimPen, bodyGeo);

            var spine = BuildStream(c =>
            {
                c.BeginFigure(new Point(14, w1 * 0.3), false, false);
                c.QuadraticBezierTo(new Point(0, w1 * 0.7), new Point(-13, w2 * 0.8), true, false);
            });
            dc.DrawGeometry(null, SpecularWhitePen, spine);

            dc.DrawEllipse(EyeDark, null, new Point(14.5, -2.8 + w1 * 0.3), 1.2, 1.2);
            dc.DrawEllipse(EyeDark, null, new Point(14.5, 2.8 + w1 * 0.3), 1.2, 1.2);
        }
        g.Freeze();
        return g;
    }

    // -------------------------------------------------------------------------
    // 3. CÁ NEON (Neon Tetra — compact side-profile with electric cyan stripe)
    // -------------------------------------------------------------------------
    private static DrawingGroup BakeNeonTetra(int variant, double phase)
    {
        Color neonColor = variant == 0 ? Color.FromArgb(245, 34, 211, 238) : Color.FromArgb(245, 56, 189, 248);
        Color redColor = variant == 0 ? Color.FromArgb(215, 244, 63, 94) : Color.FromArgb(205, 251, 113, 133);

        var bodyBrush = FreezeBrush(Color.FromArgb(130, 224, 242, 254));
        var finBrush = FreezeBrush(Color.FromArgb(75, 240, 249, 255));
        var redBrush = FreezeBrush(redColor);
        var neonPen = FreezePen(neonColor, 2.2);
        var neonGlowPen = FreezePen(Color.FromArgb(95, neonColor.R, neonColor.G, neonColor.B), 4.6);
        var rimPen = FreezePen(Color.FromArgb(165, 255, 255, 255), 0.8);

        var g = new DrawingGroup();
        using (var dc = g.Open())
        {
            double tw = Math.Sin(phase) * 3.6;

            // Translucent forked tail (side-profile)
            var tail = BuildStream(c =>
            {
                c.BeginFigure(new Point(-11, 0), true, true);
                c.LineTo(new Point(-20, -6.5 + tw * 0.5), true, false);
                c.LineTo(new Point(-15.5, tw * 0.3), true, false);
                c.LineTo(new Point(-20, 6.5 + tw * 0.5), true, false);
            });
            dc.DrawGeometry(finBrush, rimPen, tail);

            // Dorsal & ventral tiny clear fins
            var dorsal = BuildStream(c =>
            {
                c.BeginFigure(new Point(2, -4.5), true, true);
                c.QuadraticBezierTo(new Point(-3, -10.5), new Point(-6, -4), true, false);
            });
            dc.DrawGeometry(finBrush, null, dorsal);

            // Compact streamlined body
            var body = BuildStream(c =>
            {
                c.BeginFigure(new Point(13, 0), true, true);
                c.QuadraticBezierTo(new Point(4, -6.5), new Point(-12, -1.5), true, false);
                c.LineTo(new Point(-12, 1.5), true, false);
                c.QuadraticBezierTo(new Point(4, 6.5), new Point(13, 0), true, false);
            });
            dc.DrawGeometry(bodyBrush, rimPen, body);

            // Signature red lower rear half
            var redPatch = BuildStream(c =>
            {
                c.BeginFigure(new Point(1, 0.8), true, true);
                c.QuadraticBezierTo(new Point(-5, 4.8), new Point(-11.5, 1.3), true, false);
                c.LineTo(new Point(-11.5, -0.3), true, false);
                c.LineTo(new Point(1, 0.8), true, false);
            });
            dc.DrawGeometry(redBrush, null, redPatch);

            // Glowing electric cyan neon stripe
            var stripe = BuildStream(c =>
            {
                c.BeginFigure(new Point(9.5, -1.0), false, false);
                c.QuadraticBezierTo(new Point(0, -1.8), new Point(-11, -0.4), true, false);
            });
            dc.DrawGeometry(null, neonGlowPen, stripe);
            dc.DrawGeometry(null, neonPen, stripe);

            // Bright eye
            dc.DrawEllipse(EyeHighlight, null, new Point(8.8, -1.2), 1.8, 1.8);
            dc.DrawEllipse(EyeDark, null, new Point(9.1, -1.2), 1.0, 1.0);
        }
        g.Freeze();
        return g;
    }

    // -------------------------------------------------------------------------
    // 4. CÁ HỀ (Clownfish — side-profile plump orange with 3 white dark-rimmed bands)
    // -------------------------------------------------------------------------
    private static DrawingGroup BakeClownfish(int variant, double phase)
    {
        Color orange = variant == 0 ? Color.FromArgb(215, 249, 115, 22) : Color.FromArgb(215, 251, 146, 60);
        var bodyBrush = FreezeBrush(orange);
        var finBrush = FreezeBrush(Color.FromArgb(185, orange.R, orange.G, orange.B));
        var whiteBandBrush = FreezeBrush(Color.FromArgb(230, 255, 255, 255));
        var bandEdgePen = FreezePen(Color.FromArgb(175, 15, 23, 42), 1.05);
        var finTipPen = FreezePen(Color.FromArgb(180, 15, 23, 42), 1.15);
        var glowPen = FreezePen(Color.FromArgb(42, 253, 186, 116), 3.0);

        var g = new DrawingGroup();
        using (var dc = g.Open())
        {
            double w = Math.Sin(phase) * 3.8;
            double finW = Math.Sin(phase + 0.8) * 2.5;

            // Rounded paddle tail
            var tail = BuildStream(c =>
            {
                c.BeginFigure(new Point(-14, 0), true, true);
                c.BezierTo(new Point(-24, -10 + w * 0.6), new Point(-26, 10 + w * 0.6), new Point(-14, 0), true, false);
            });
            dc.DrawGeometry(finBrush, finTipPen, tail);

            // Double rounded dorsal fins + bottom fin
            var dorsal = BuildStream(c =>
            {
                c.BeginFigure(new Point(7, -8.5), true, true);
                c.QuadraticBezierTo(new Point(1, -16), new Point(-4, -9), true, false);
                c.QuadraticBezierTo(new Point(-9, -15), new Point(-13, -5.5), true, false);
            });
            var ventral = BuildStream(c =>
            {
                c.BeginFigure(new Point(-2, 8.5), true, true);
                c.QuadraticBezierTo(new Point(-8, 14.5), new Point(-13, 5.5), true, false);
            });
            dc.DrawGeometry(finBrush, finTipPen, dorsal);
            dc.DrawGeometry(finBrush, finTipPen, ventral);

            // Plump rounded Clownfish body
            var body = BuildStream(c =>
            {
                c.BeginFigure(new Point(17, 0.5), true, true);
                c.BezierTo(new Point(14, -11.5), new Point(-6, -12.0), new Point(-15, -2.5), true, false);
                c.LineTo(new Point(-15, 2.5), true, false);
                c.BezierTo(new Point(-6, 12.0), new Point(14, 11.5), new Point(17, 0.5), true, false);
            });
            dc.DrawGeometry(null, glowPen, body);
            dc.DrawGeometry(bodyBrush, finTipPen, body);

            // 3 iconic curved white bands with thin dark outlines
            var band1 = BuildStream(c =>
            {
                c.BeginFigure(new Point(9.5, -7.8), true, true);
                c.QuadraticBezierTo(new Point(6.5, 0), new Point(9.5, 7.8), true, false);
                c.LineTo(new Point(6.0, 8.8), true, false);
                c.QuadraticBezierTo(new Point(3.2, 0), new Point(6.0, -8.8), true, false);
            });
            var band2 = BuildStream(c =>
            {
                c.BeginFigure(new Point(0.5, -9.8), true, true);
                c.QuadraticBezierTo(new Point(-2.5, 0), new Point(0.5, 9.8), true, false);
                c.LineTo(new Point(-3.8, 9.2), true, false);
                c.QuadraticBezierTo(new Point(-6.2, 0), new Point(-3.8, -9.2), true, false);
            });
            var band3 = BuildStream(c =>
            {
                c.BeginFigure(new Point(-10.5, -5.8), true, true);
                c.QuadraticBezierTo(new Point(-11.8, 0), new Point(-10.5, 5.8), true, false);
                c.LineTo(new Point(-13.2, 4.4), true, false);
                c.QuadraticBezierTo(new Point(-14.2, 0), new Point(-13.2, -4.4), true, false);
            });
            dc.DrawGeometry(whiteBandBrush, bandEdgePen, band1);
            dc.DrawGeometry(whiteBandBrush, bandEdgePen, band2);
            dc.DrawGeometry(whiteBandBrush, bandEdgePen, band3);

            // Fluttering pectoral fin
            var pec = BuildStream(c =>
            {
                c.BeginFigure(new Point(4, 2), true, true);
                c.QuadraticBezierTo(new Point(-2, 9 + finW), new Point(-5, 3 + finW * 0.5), true, false);
            });
            dc.DrawGeometry(finBrush, finTipPen, pec);

            // Specular glass highlight + bright eye
            var hl = BuildStream(c =>
            {
                c.BeginFigure(new Point(11, -5.5), false, false);
                c.QuadraticBezierTo(new Point(1, -7.8), new Point(-8, -5.0), true, false);
            });
            dc.DrawGeometry(null, SpecularSoftPen, hl);

            dc.DrawEllipse(EyeRingGold, null, new Point(12.2, -1.8), 2.1, 2.1);
            dc.DrawEllipse(EyeDark, null, new Point(12.5, -1.8), 1.25, 1.25);
            dc.DrawEllipse(EyeHighlight, null, new Point(12.9, -2.3), 0.45, 0.45);
        }
        g.Freeze();
        return g;
    }

    // -------------------------------------------------------------------------
    // 5. CÁ DĨA / CÁ THIÊN THẦN (Angelfish — tall triangular silhouette, long fins)
    // -------------------------------------------------------------------------
    private static DrawingGroup BakeAngelfish(int variant, double phase)
    {
        (Color body, Color stripe, Color fin, Color rim) = variant switch
        {
            0 => (Color.FromArgb(148, 226, 232, 240), Color.FromArgb(110, 51, 65, 85),
                  Color.FromArgb(105, 186, 230, 253), Color.FromArgb(195, 255, 255, 255)), // Silver Pearl
            1 => (Color.FromArgb(152, 254, 243, 199), Color.FromArgb(105, 217, 119, 6),
                  Color.FromArgb(102, 253, 230, 138), Color.FromArgb(195, 255, 251, 235)), // Champagne Gold
            _ => (Color.FromArgb(135, 165, 243, 252), Color.FromArgb(100, 14, 116, 144),
                  Color.FromArgb(95, 125, 211, 252), Color.FromArgb(200, 224, 242, 254)) // Aqua Glass
        };

        var bodyBrush = FreezeBrush(body);
        var stripeBrush = FreezeBrush(stripe);
        var finBrush = FreezeBrush(fin);
        var rimPen = FreezePen(rim, 1.0);
        var filamentPen = FreezePen(rim, 0.9);
        var glowPen = FreezePen(Color.FromArgb(40, fin.R, fin.G, fin.B), 3.4);

        var g = new DrawingGroup();
        using (var dc = g.Open())
        {
            double waveTop = Math.Sin(phase) * 4.5;
            double waveBot = Math.Sin(phase - 0.8) * 4.5;
            double tailW = Math.Sin(phase - 1.2) * 3.5;

            // Delicate lyre tail
            var tail = BuildStream(c =>
            {
                c.BeginFigure(new Point(-14, 0), true, true);
                c.QuadraticBezierTo(new Point(-23, -8 + tailW), new Point(-29, -12 + tailW), true, false);
                c.QuadraticBezierTo(new Point(-21, tailW * 0.5), new Point(-29, 12 + tailW), true, false);
                c.QuadraticBezierTo(new Point(-23, 8 + tailW), new Point(-14, 0), true, false);
            });
            dc.DrawGeometry(finBrush, rimPen, tail);

            // Tall sweeping dorsal & anal fins (characteristic triangle profile)
            var dorsal = BuildStream(c =>
            {
                c.BeginFigure(new Point(8, -9), true, true);
                c.BezierTo(new Point(-2, -26), new Point(-14, -36 + waveTop), new Point(-26, -34 + waveTop), true, false);
                c.QuadraticBezierTo(new Point(-16, -20 + waveTop * 0.5), new Point(-12, -5), true, false);
            });
            var anal = BuildStream(c =>
            {
                c.BeginFigure(new Point(6, 9), true, true);
                c.BezierTo(new Point(-2, 26), new Point(-14, 36 + waveBot), new Point(-26, 34 + waveBot), true, false);
                c.QuadraticBezierTo(new Point(-16, 20 + waveBot * 0.5), new Point(-12, 5), true, false);
            });
            dc.DrawGeometry(finBrush, rimPen, dorsal);
            dc.DrawGeometry(finBrush, rimPen, anal);

            // Slender trailing pelvic feelers
            var feeler = BuildStream(c =>
            {
                c.BeginFigure(new Point(8, 7), false, false);
                c.QuadraticBezierTo(new Point(2, 22), new Point(-8, 30 + waveBot * 0.8), true, false);
            });
            dc.DrawGeometry(null, filamentPen, feeler);

            // Diamond/triangular tall body
            var bodyGeo = BuildStream(c =>
            {
                c.BeginFigure(new Point(19, 0), true, true);
                c.QuadraticBezierTo(new Point(7, -14), new Point(-5, -15), true, false);
                c.QuadraticBezierTo(new Point(-13, -9), new Point(-15, 0), true, false);
                c.QuadraticBezierTo(new Point(-13, 9), new Point(-5, 15), true, false);
                c.QuadraticBezierTo(new Point(7, 14), new Point(19, 0), true, false);
            });
            dc.DrawGeometry(null, glowPen, bodyGeo);
            dc.DrawGeometry(bodyBrush, rimPen, bodyGeo);

            // Subtle vertical translucent stripes
            dc.DrawRectangle(stripeBrush, null, new Rect(5.5, -9.5, 2.6, 19));
            dc.DrawRectangle(stripeBrush, null, new Rect(-2.5, -13.5, 3.0, 27));
            dc.DrawRectangle(stripeBrush, null, new Rect(-10.0, -9.0, 2.5, 18));

            // Specular highlight & eye
            dc.DrawLine(SpecularWhitePen, new Point(13, -4.5), new Point(-4, -10.5));
            dc.DrawEllipse(EyeHighlight, null, new Point(11.5, -2.5), 2.1, 2.1);
            dc.DrawEllipse(EyeDark, null, new Point(11.9, -2.5), 1.25, 1.25);
        }
        g.Freeze();
        return g;
    }

    // -------------------------------------------------------------------------
    // 6. CÁ ĐUỐI NHỎ (Mini Manta Ray — top-down gliding wings + whip tail)
    // -------------------------------------------------------------------------
    private static DrawingGroup BakeMantaRay(int variant, double phase)
    {
        (Color body, Color mark, Color rim, Color glow) = variant switch
        {
            0 => (Color.FromArgb(145, 30, 58, 138), Color.FromArgb(95, 125, 211, 252),
                  Color.FromArgb(175, 186, 230, 253), Color.FromArgb(46, 56, 189, 248)), // Sapphire Manta
            _ => (Color.FromArgb(142, 17, 94, 89), Color.FromArgb(95, 153, 246, 228),
                  Color.FromArgb(175, 204, 251, 241), Color.FromArgb(44, 45, 212, 191)) // Teal Glass Manta
        };

        var bodyBrush = FreezeBrush(body);
        var markBrush = FreezeBrush(mark);
        var rimPen = FreezePen(rim, 1.1);
        var glowPen = FreezePen(glow, 4.4);
        var tailPen = FreezePen(Color.FromArgb(175, body.R, body.G, body.B), 2.0);
        var tailRimPen = FreezePen(rim, 0.85);

        var g = new DrawingGroup();
        using (var dc = g.Open())
        {
            // Majestic slow wingtip flap (wings sweep backward & narrow slightly on stroke)
            double flap = Math.Sin(phase);
            double wingSpan = 38.0 - Math.Abs(flap) * 6.5;
            double tipX = -4.0 + flap * 7.5;
            double tailW1 = Math.Sin(phase - 1.2) * 5.0;
            double tailW2 = Math.Sin(phase - 2.4) * 10.0;

            // Long graceful whip tail
            var tailGeo = BuildStream(c =>
            {
                c.BeginFigure(new Point(-18, 0), false, false);
                c.QuadraticBezierTo(new Point(-38, tailW1), new Point(-62, tailW2), true, false);
            });
            dc.DrawGeometry(null, tailPen, tailGeo);
            dc.DrawGeometry(null, tailRimPen, tailGeo);

            // Wide gliding manta body + cephalic lobes (front horns)
            var wings = BuildStream(c =>
            {
                c.BeginFigure(new Point(22, -4.5), true, true);
                // Left cephalic horn
                c.QuadraticBezierTo(new Point(28, -6.5), new Point(26, -9.5), true, false);
                c.QuadraticBezierTo(new Point(19, -11), new Point(15, -13), true, false);
                // Left broad wing
                c.BezierTo(new Point(8, -26), new Point(tipX + 6, -wingSpan), new Point(tipX, -wingSpan), true, false);
                c.BezierTo(new Point(tipX - 8, -wingSpan * 0.72), new Point(-11, -15), new Point(-20, -3.5), true, false);
                // Tail base
                c.LineTo(new Point(-20, 3.5), true, false);
                // Right broad wing
                c.BezierTo(new Point(-11, 15), new Point(tipX - 8, wingSpan * 0.72), new Point(tipX, wingSpan), true, false);
                c.BezierTo(new Point(tipX + 6, wingSpan), new Point(8, 26), new Point(15, 13), true, false);
                // Right cephalic horn
                c.QuadraticBezierTo(new Point(19, 11), new Point(26, 9.5), true, false);
                c.QuadraticBezierTo(new Point(28, 6.5), new Point(22, 4.5), true, false);
                c.QuadraticBezierTo(new Point(19, 0), new Point(22, -4.5), true, false);
            });
            dc.DrawGeometry(null, glowPen, wings);
            dc.DrawGeometry(bodyBrush, rimPen, wings);

            // Pale liquid-glass shoulder chevron markings
            var markL = BuildStream(c =>
            {
                c.BeginFigure(new Point(12, -5.5), true, true);
                c.QuadraticBezierTo(new Point(4, -14), new Point(-3, -10), true, false);
                c.QuadraticBezierTo(new Point(3, -7), new Point(12, -5.5), true, false);
            });
            var markR = BuildStream(c =>
            {
                c.BeginFigure(new Point(12, 5.5), true, true);
                c.QuadraticBezierTo(new Point(4, 14), new Point(-3, 10), true, false);
                c.QuadraticBezierTo(new Point(3, 7), new Point(12, 5.5), true, false);
            });
            dc.DrawGeometry(markBrush, null, markL);
            dc.DrawGeometry(markBrush, null, markR);

            // Dorsal glass spine sheen
            dc.DrawLine(SpecularSoftPen, new Point(16, 0), new Point(-14, 0));
        }
        g.Freeze();
        return g;
    }

    // -------------------------------------------------------------------------
    // 7. SỨA THỦY TINH (Glass Jellyfish — upright pulsing dome + trailing tentacles)
    // -------------------------------------------------------------------------
    private static DrawingGroup BakeJellyfish(int variant, double phase)
    {
        (Color dome, Color inner, Color rim, Color glow) = variant switch
        {
            0 => (Color.FromArgb(72, 56, 189, 248), Color.FromArgb(95, 186, 230, 253),
                  Color.FromArgb(205, 125, 211, 252), Color.FromArgb(55, 56, 189, 248)), // Ice Cyan
            1 => (Color.FromArgb(72, 168, 85, 247), Color.FromArgb(95, 233, 213, 255),
                  Color.FromArgb(205, 216, 180, 254), Color.FromArgb(55, 168, 85, 247)), // Aurora Violet
            _ => (Color.FromArgb(72, 244, 114, 182), Color.FromArgb(95, 252, 231, 243),
                  Color.FromArgb(205, 251, 207, 232), Color.FromArgb(55, 244, 114, 182)) // Rose Pearl
        };

        var domeBrush = FreezeBrush(dome);
        var innerBrush = FreezeBrush(inner);
        var rimPen = FreezePen(rim, 1.25);
        var glowPen = FreezePen(glow, 4.2);
        var tentaclePen = FreezePen(Color.FromArgb(145, rim.R, rim.G, rim.B), 1.0);
        var fineTentaclePen = FreezePen(Color.FromArgb(95, 255, 255, 255), 0.75);

        var g = new DrawingGroup();
        using (var dc = g.Open())
        {
            // Pulsing bell contraction (pulse = +1 expanded, -1 contracted)
            double pulse = Math.Sin(phase);
            double bellW = 19.0 + pulse * 3.4;
            double bellH = 16.5 - pulse * 2.4;

            // 6 delicate flowing tentacles hanging below bell
            double[] offsets = [-11.5, -6.8, -2.2, 2.2, 6.8, 11.5];
            double[] lengths = [28.0, 38.0, 44.0, 42.0, 36.0, 26.0];
            for (int t = 0; t < offsets.Length; t++)
            {
                double x0 = offsets[t] * (bellW / 19.0);
                double len = lengths[t];
                double sway1 = Math.Sin(phase - 0.9 - t * 0.55) * 5.2;
                double sway2 = Math.Sin(phase - 2.1 - t * 0.55) * 8.5;
                var tent = BuildStream(c =>
                {
                    c.BeginFigure(new Point(x0, 2), false, false);
                    c.BezierTo(
                        new Point(x0 + sway1, len * 0.38),
                        new Point(x0 - sway1 * 0.6, len * 0.72),
                        new Point(x0 + sway2, len), true, false);
                });
                dc.DrawGeometry(null, (t == 2 || t == 3) ? tentaclePen : fineTentaclePen, tent);
            }

            // Inner luminous radial organ
            dc.DrawEllipse(innerBrush, null, new Point(0, -bellH * 0.38), bellW * 0.42, bellH * 0.32);

            // Translucent crystalline dome bell
            var bell = BuildStream(c =>
            {
                c.BeginFigure(new Point(-bellW, 2), true, true);
                c.BezierTo(
                    new Point(-bellW * 0.96, -bellH * 1.15),
                    new Point(bellW * 0.96, -bellH * 1.15),
                    new Point(bellW, 2), true, false);
                // Soft scalloped bottom rim
                c.QuadraticBezierTo(new Point(bellW * 0.5, 5.5), new Point(0, 2.5), true, false);
                c.QuadraticBezierTo(new Point(-bellW * 0.5, 5.5), new Point(-bellW, 2), true, false);
            });
            dc.DrawGeometry(null, glowPen, bell);
            dc.DrawGeometry(domeBrush, rimPen, bell);

            // Curved glass specular reflection arc on upper left of dome
            var spec = BuildStream(c =>
            {
                c.BeginFigure(new Point(-bellW * 0.65, -bellH * 0.25), false, false);
                c.QuadraticBezierTo(new Point(-bellW * 0.35, -bellH * 0.88), new Point(bellW * 0.15, -bellH * 0.85), true, false);
            });
            dc.DrawGeometry(null, SpecularWhitePen, spec);
        }
        g.Freeze();
        return g;
    }

    // -------------------------------------------------------------------------
    // 8. CÁ THỦY TINH (Neon Glass Fish — crystal clear body, specular rim & glass ribs)
    // -------------------------------------------------------------------------
    private static DrawingGroup BakeNeonGlass(int variant, double phase)
    {
        (Color tint, Color rim, Color glow) = variant switch
        {
            0 => (Color.FromArgb(46, 56, 189, 248), Color.FromArgb(215, 186, 230, 253), Color.FromArgb(56, 56, 189, 248)),
            1 => (Color.FromArgb(46, 167, 139, 250), Color.FromArgb(215, 221, 214, 254), Color.FromArgb(56, 168, 85, 247)),
            _ => (Color.FromArgb(44, 45, 212, 191), Color.FromArgb(215, 204, 251, 241), Color.FromArgb(54, 20, 184, 166))
        };

        var bodyBrush = FreezeBrush(tint);
        var finBrush = FreezeBrush(Color.FromArgb(34, rim.R, rim.G, rim.B));
        var rimPen = FreezePen(rim, 1.2);
        var glowPen = FreezePen(glow, 4.2);
        var bonePen = FreezePen(Color.FromArgb(165, 255, 255, 255), 0.95);
        var ribPen = FreezePen(Color.FromArgb(110, rim.R, rim.G, rim.B), 0.75);

        var g = new DrawingGroup();
        using (var dc = g.Open())
        {
            double w0 = Math.Sin(phase) * 0.9;
            double w1 = Math.Sin(phase - 0.65) * 2.2;
            double w2 = Math.Sin(phase - 1.35) * 4.5;
            double w3 = Math.Sin(phase - 2.10) * 7.8;
            double w4 = Math.Sin(phase - 2.85) * 11.8;
            double w5 = Math.Sin(phase - 3.55) * 15.8;
            double finSweep = Math.Sin(phase - 0.5) * 2.8;

            // Translucent glass pectoral fins
            var lFin = BuildStream(c =>
            {
                c.BeginFigure(new Point(8, -5.5 + w0), true, true);
                c.QuadraticBezierTo(new Point(1, -17.5 + finSweep), new Point(-10, -14.5 + finSweep), true, false);
                c.QuadraticBezierTo(new Point(-4, -7.5 + w1), new Point(-2, -5.5 + w1), true, false);
            });
            var rFin = BuildStream(c =>
            {
                c.BeginFigure(new Point(8, 5.5 + w0), true, true);
                c.QuadraticBezierTo(new Point(1, 17.5 + finSweep), new Point(-10, 14.5 + finSweep), true, false);
                c.QuadraticBezierTo(new Point(-4, 7.5 + w1), new Point(-2, 5.5 + w1), true, false);
            });
            dc.DrawGeometry(finBrush, rimPen, lFin);
            dc.DrawGeometry(finBrush, rimPen, rFin);

            // Flowing glass veil tail
            var tail = BuildStream(c =>
            {
                c.BeginFigure(new Point(-25, w3), true, true);
                c.QuadraticBezierTo(new Point(-36, w4 - 11), new Point(-51, w5 - 15), true, false);
                c.QuadraticBezierTo(new Point(-42, w5), new Point(-51, w5 + 15), true, false);
                c.QuadraticBezierTo(new Point(-36, w4 + 11), new Point(-25, w3), true, false);
            });
            dc.DrawGeometry(finBrush, rimPen, tail);

            // Crystal-clear glass silhouette
            var body = BuildStream(c =>
            {
                var nose = new Point(21, w0);
                c.BeginFigure(nose, true, true);
                c.BezierTo(new Point(16, -7.6 + w0), new Point(4, -7.8 + w1), new Point(-7, -5.5 + w2), true, false);
                c.QuadraticBezierTo(new Point(-17, -2.6 + w3), new Point(-27, w3), true, false);
                c.QuadraticBezierTo(new Point(-17, 2.6 + w3), new Point(-7, 5.5 + w2), true, false);
                c.BezierTo(new Point(4, 7.8 + w1), new Point(16, 7.6 + w0), nose, true, false);
            });
            dc.DrawGeometry(null, glowPen, body);
            dc.DrawGeometry(bodyBrush, rimPen, body);

            // Delicate visible crystalline spine + fine rib arcs (signature Glass Fish detail!)
            var spine = BuildStream(c =>
            {
                c.BeginFigure(new Point(12, w0), false, false);
                c.QuadraticBezierTo(new Point(0, w1), new Point(-23, w3), true, false);
            });
            dc.DrawGeometry(null, bonePen, spine);

            // 4 tiny glass rib chevrons along mid-body
            double[] ribX = [6, 1, -4, -9];
            double[] ribW = [w0 * 0.5 + w1 * 0.5, w1, w1 * 0.5 + w2 * 0.5, w2];
            double[] ribSpan = [4.6, 5.0, 4.2, 3.3];
            for (int r = 0; r < ribX.Length; r++)
            {
                double rx = ribX[r], rw = ribW[r], rs = ribSpan[r];
                dc.DrawLine(ribPen, new Point(rx, rw), new Point(rx - 3.2, rw - rs));
                dc.DrawLine(ribPen, new Point(rx, rw), new Point(rx - 3.2, rw + rs));
            }

            // Glassy eyes
            dc.DrawEllipse(EyeHighlight, null, new Point(15, -3.3 + w0), 1.5, 1.5);
            dc.DrawEllipse(EyeHighlight, null, new Point(15, 3.3 + w0), 1.5, 1.5);
            dc.DrawEllipse(EyeDark, null, new Point(15.2, -3.3 + w0), 0.85, 0.85);
            dc.DrawEllipse(EyeDark, null, new Point(15.2, 3.3 + w0), 0.85, 0.85);
        }
        g.Freeze();
        return g;
    }

    private static StreamGeometry BuildStream(Action<StreamGeometryContext> draw)
    {
        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            draw(ctx);
        }
        geo.Freeze();
        return geo;
    }

    private static SolidColorBrush FreezeBrush(Color c)
    {
        uint key = ((uint)c.A << 24) | ((uint)c.R << 16) | ((uint)c.G << 8) | c.B;
        if (BrushPool.TryGetValue(key, out var existing))
            return existing;

        var b = new SolidColorBrush(c);
        b.Freeze();
        BrushPool[key] = b;
        return b;
    }

    private static Pen FreezePen(Color c, double thickness)
    {
        uint key = ((uint)c.A << 24) | ((uint)c.R << 16) | ((uint)c.G << 8) | c.B;
        var penKey = (key, (int)Math.Round(thickness * 10.0));
        if (PenPool.TryGetValue(penKey, out var existing))
            return existing;

        var p = new Pen(FreezeBrush(c), thickness)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round
        };
        p.Freeze();
        PenPool[penKey] = p;
        return p;
    }
}
