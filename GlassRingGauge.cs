using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using WpfColor = System.Windows.Media.Color;
using WpfPoint = System.Windows.Point;

namespace LiquidNook;

/// <summary>
/// Pure-vector 3D Liquid Glass circular ring gauge (matches the glowing glass torus gauges
/// for CPU &amp; RAM in the System Monitor concept). Zero bitmap effects for Retina crispness.
/// </summary>
public sealed class GlassRingGauge : Grid
{
    private readonly Path _glowArc;
    private readonly Path _mainArc;
    private readonly Path _specularArc;
    private readonly TextBlock _valueText;

    private const double SizePx = 88.0;
    private const double Center = 44.0;
    private const double Radius = 34.5;
    private const double RingThickness = 7.2;

    public GlassRingGauge()
    {
        Width = SizePx;
        Height = SizePx;

        var canvas = new Canvas { Width = SizePx, Height = SizePx };

        // 1. Recessed 3D glass tube track (outer rim, translucent trough, inner rim)
        var trackOuterRim = new Ellipse
        {
            Width = (Radius + RingThickness / 2 + 1.0) * 2,
            Height = (Radius + RingThickness / 2 + 1.0) * 2,
            Stroke = new LinearGradientBrush(
                WpfColor.FromArgb(0x78, 0xFF, 0xFF, 0xFF),
                WpfColor.FromArgb(0x38, 0xBA, 0xE6, 0xFD),
                45.0),
            StrokeThickness = 0.85
        };
        Canvas.SetLeft(trackOuterRim, Center - trackOuterRim.Width / 2);
        Canvas.SetTop(trackOuterRim, Center - trackOuterRim.Height / 2);
        canvas.Children.Add(trackOuterRim);

        var trackTube = new Ellipse
        {
            Width = Radius * 2,
            Height = Radius * 2,
            Stroke = new SolidColorBrush(WpfColor.FromArgb(0x22, 0xFF, 0xFF, 0xFF)),
            StrokeThickness = RingThickness
        };
        Canvas.SetLeft(trackTube, Center - Radius);
        Canvas.SetTop(trackTube, Center - Radius);
        canvas.Children.Add(trackTube);

        var trackInnerRim = new Ellipse
        {
            Width = (Radius - RingThickness / 2 - 0.8) * 2,
            Height = (Radius - RingThickness / 2 - 0.8) * 2,
            Stroke = new LinearGradientBrush(
                WpfColor.FromArgb(0x30, 0xFF, 0xFF, 0xFF),
                WpfColor.FromArgb(0x68, 0xFF, 0xFF, 0xFF),
                45.0),
            StrokeThickness = 0.75
        };
        Canvas.SetLeft(trackInnerRim, Center - trackInnerRim.Width / 2);
        Canvas.SetTop(trackInnerRim, Center - trackInnerRim.Height / 2);
        canvas.Children.Add(trackInnerRim);

        // 2. Soft outer neon halo arc (pure vector wide semi-transparent stroke, zero bitmap blur!)
        _glowArc = new Path
        {
            StrokeThickness = RingThickness + 5.5,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            Opacity = 0.28
        };
        canvas.Children.Add(_glowArc);

        // 3. Main glowing gradient value arc
        _mainArc = new Path
        {
            StrokeThickness = RingThickness,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round
        };
        canvas.Children.Add(_mainArc);

        // 4. Crisp glossy white glass tube highlight running along the center of the active arc
        _specularArc = new Path
        {
            Stroke = new SolidColorBrush(WpfColor.FromArgb(0x88, 0xFF, 0xFF, 0xFF)),
            StrokeThickness = 1.4,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round
        };
        canvas.Children.Add(_specularArc);

        // 5. Top curved glass dome sheen inside the ring center
        var innerGlassFill = new Ellipse
        {
            Width = (Radius - RingThickness / 2 - 1.5) * 2,
            Height = (Radius - RingThickness / 2 - 1.5) * 2,
            Fill = new LinearGradientBrush(
                WpfColor.FromArgb(0x22, 0xFF, 0xFF, 0xFF),
                WpfColor.FromArgb(0x04, 0xFF, 0xFF, 0xFF),
                90.0)
        };
        Canvas.SetLeft(innerGlassFill, Center - innerGlassFill.Width / 2);
        Canvas.SetTop(innerGlassFill, Center - innerGlassFill.Height / 2);
        canvas.Children.Add(innerGlassFill);

        Children.Add(canvas);

        // 6. Centered Percentage Readout
        _valueText = new TextBlock
        {
            Text = "0%",
            FontFamily = new FontFamily("Segoe UI Variable Display, Segoe UI"),
            FontSize = 18.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        Children.Add(_valueText);

        SetColors(WpfColor.FromRgb(0x38, 0xBD, 0xF8), WpfColor.FromRgb(0xA5, 0xF3, 0xFC));
        SetPercentage(0);
    }

    public void SetColors(WpfColor startColor, WpfColor endColor)
    {
        var grad = new LinearGradientBrush(startColor, endColor, 35.0);
        grad.Freeze();
        _mainArc.Stroke = grad;
        _glowArc.Stroke = grad;
    }

    public void SetTextColor(Brush brush)
    {
        _valueText.Foreground = brush;
    }

    public void SetPercentage(double pct)
    {
        pct = Math.Clamp(pct, 0, 100);
        _valueText.Text = $"{pct:0}%";

        double sweepAngle = Math.Clamp(pct / 100.0 * 359.6, 2.0, 359.6);
        var geom = BuildArcGeometry(Center, Center, Radius, -90.0, sweepAngle);
        _glowArc.Data = geom;
        _mainArc.Data = geom;
        _specularArc.Data = BuildArcGeometry(Center, Center, Radius + 0.6, -90.0, sweepAngle);
    }

    private static Geometry BuildArcGeometry(double cx, double cy, double r, double startAngleDeg, double sweepAngleDeg)
    {
        double startRad = startAngleDeg * Math.PI / 180.0;
        double endRad = (startAngleDeg + sweepAngleDeg) * Math.PI / 180.0;

        var startPt = new WpfPoint(cx + r * Math.Cos(startRad), cy + r * Math.Sin(startRad));
        var endPt = new WpfPoint(cx + r * Math.Cos(endRad), cy + r * Math.Sin(endRad));

        var fig = new PathFigure { StartPoint = startPt, IsClosed = false };
        fig.Segments.Add(new ArcSegment
        {
            Point = endPt,
            Size = new Size(r, r),
            IsLargeArc = sweepAngleDeg > 180.0,
            SweepDirection = SweepDirection.Clockwise
        });

        var geom = new PathGeometry();
        geom.Figures.Add(fig);
        geom.Freeze();
        return geom;
    }
}
