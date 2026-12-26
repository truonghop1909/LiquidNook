using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace LiquidNook;

/// <summary>
/// Provides fluid iOS/macOS-like fade + gentle rise entrance transitions for all desktop widgets
/// so startup and show/hide feel instantaneous and cohesive instead of abrupt pop-in.
/// </summary>
internal static class WindowEntranceHelper
{
    public static void PlaySmoothEntrance(Window window)
    {
        if (window.Content is not FrameworkElement root)
            return;

        root.Opacity = 0.0;

        var translate = new TranslateTransform(0, 10);
        var scale = new ScaleTransform(0.975, 0.975);
        var group = new TransformGroup();
        group.Children.Add(scale);
        group.Children.Add(translate);

        root.RenderTransformOrigin = new Point(0.5, 0.5);
        root.RenderTransform = group;

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var dur = TimeSpan.FromMilliseconds(280);

        var fadeAnim = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(240)) { EasingFunction = ease };
        var slideAnim = new DoubleAnimation(10.0, 0.0, dur) { EasingFunction = ease };
        var scaleAnim = new DoubleAnimation(0.975, 1.0, dur) { EasingFunction = ease };

        scaleAnim.Completed += (_, _) =>
        {
            // Clear temporary transform once settled so vector text stays 100% pixel-snapped
            root.RenderTransform = Transform.Identity;
        };

        root.BeginAnimation(UIElement.OpacityProperty, fadeAnim);
        translate.BeginAnimation(TranslateTransform.YProperty, slideAnim);
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleAnim);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleAnim);
    }
}
