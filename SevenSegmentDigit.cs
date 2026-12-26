using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using WpfBrush = System.Windows.Media.Brush;
using WpfBrushes = System.Windows.Media.Brushes;
using WpfColor = System.Windows.Media.Color;

namespace LiquidNook;

/// <summary>
/// Crisp vector 7-segment Liquid Glass digit control (zero external fonts, ultra-low RAM).
/// Matches the translucent crystal-segment aesthetic in the user's reference clock.
/// </summary>
public sealed class SevenSegmentDigit : Viewbox
{
    // Bitmask: bit0=A(top), bit1=B(top-right), bit2=C(bot-right), bit3=D(bottom),
    //          bit4=E(bot-left), bit5=F(top-left), bit6=G(middle)
    private static readonly int[] DigitMasks =
    [
        0b0111111, // 0
        0b0000110, // 1
        0b1011011, // 2
        0b1001111, // 3
        0b1100110, // 4
        0b1101101, // 5
        0b1111101, // 6
        0b0000111, // 7
        0b1111111, // 8
        0b1101111  // 9
    ];

    private readonly Path[] _segments = new Path[7];
    private WpfBrush _activeFill = new SolidColorBrush(WpfColor.FromArgb(0xDC, 0xFF, 0xFF, 0xFF));
    private WpfBrush _activeStroke = new SolidColorBrush(WpfColor.FromArgb(0x90, 0xFF, 0xFF, 0xFF));
    private WpfBrush _inactiveFill = new SolidColorBrush(WpfColor.FromArgb(0x1E, 0xFF, 0xFF, 0xFF));
    private WpfBrush _inactiveStroke = new SolidColorBrush(WpfColor.FromArgb(0x16, 0xFF, 0xFF, 0xFF));

    private int _value = -1; // -1 = blank (dimmed 8)

    public SevenSegmentDigit()
    {
        Stretch = Stretch.Uniform;

        var canvas = new Canvas { Width = 54, Height = 92 };

        // Chamfered 7-segment polygon geometries (sleek futuristic glass look)
        string[] paths =
        [
            "M 9,3 L 45,3 L 49,7 L 43,13 L 11,13 L 5,7 Z",       // A (top)
            "M 47,9 L 51,13 L 51,41 L 47,45 L 41,39 L 41,15 Z",  // B (top-right)
            "M 47,47 L 51,51 L 51,79 L 47,83 L 41,77 L 41,53 Z", // C (bot-right)
            "M 11,79 L 43,79 L 49,85 L 45,89 L 9,89 L 5,85 Z",   // D (bottom)
            "M 7,47 L 13,53 L 13,77 L 7,83 L 3,79 L 3,51 Z",     // E (bot-left)
            "M 7,9 L 13,15 L 13,39 L 7,45 L 3,41 L 3,13 Z",      // F (top-left)
            "M 10,41 L 44,41 L 48,46 L 44,51 L 10,51 L 6,46 Z"   // G (middle)
        ];

        for (int i = 0; i < 7; i++)
        {
            var seg = new Path
            {
                Data = Geometry.Parse(paths[i]),
                StrokeThickness = 0.85,
                StrokeLineJoin = PenLineJoin.Round
            };
            _segments[i] = seg;
            canvas.Children.Add(seg);
        }

        Child = canvas;
        UpdateVisuals();
    }

    public int Value
    {
        get => _value;
        set
        {
            if (_value == value) return;
            _value = value;
            UpdateVisuals();
        }
    }

    public void SetPalette(bool darkText)
    {
        if (darkText)
        {
            _activeFill = new SolidColorBrush(WpfColor.FromArgb(0xDC, 0x16, 0x1E, 0x2E));
            _activeStroke = new SolidColorBrush(WpfColor.FromArgb(0x66, 0xFF, 0xFF, 0xFF));
            _inactiveFill = new SolidColorBrush(WpfColor.FromArgb(0x16, 0x16, 0x1E, 0x2E));
            _inactiveStroke = new SolidColorBrush(WpfColor.FromArgb(0x10, 0x16, 0x1E, 0x2E));
        }
        else
        {
            _activeFill = new SolidColorBrush(WpfColor.FromArgb(0xD8, 0xFF, 0xFF, 0xFF));
            _activeStroke = new SolidColorBrush(WpfColor.FromArgb(0xA0, 0xFF, 0xFF, 0xFF));
            _inactiveFill = new SolidColorBrush(WpfColor.FromArgb(0x18, 0xFF, 0xFF, 0xFF));
            _inactiveStroke = new SolidColorBrush(WpfColor.FromArgb(0x18, 0xFF, 0xFF, 0xFF));
        }

        _activeFill.Freeze();
        _activeStroke.Freeze();
        _inactiveFill.Freeze();
        _inactiveStroke.Freeze();
        UpdateVisuals();
    }

    private void UpdateVisuals()
    {
        int mask = (_value >= 0 && _value <= 9) ? DigitMasks[_value] : 0;
        for (int i = 0; i < 7; i++)
        {
            bool on = (mask & (1 << i)) != 0;
            _segments[i].Fill = on ? _activeFill : _inactiveFill;
            _segments[i].Stroke = on ? _activeStroke : _inactiveStroke;
        }
    }
}
