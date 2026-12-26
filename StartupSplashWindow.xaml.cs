using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace LiquidNook;

public partial class StartupSplashWindow : Window
{
    public StartupSplashWindow()
    {
        InitializeComponent();

        var wa = SystemParameters.WorkArea;
        Left = wa.Left + (wa.Width - Width) / 2.0;
        Top = wa.Bottom - Height - 28.0;

        SourceInitialized += (_, _) =>
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            NativeInterop.HideFromAltTab(hwnd);
        };

        Loaded += (_, _) => PlayEntrance();
    }

    public void UpdateStatus(string status)
    {
        StatusText.Text = status;
    }

    private void PlayEntrance()
    {
        var spin = new DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(850))
        {
            RepeatBehavior = RepeatBehavior.Forever
        };
        SpinnerRotate.BeginAnimation(RotateTransform.AngleProperty, spin);

        var ease = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.35 };
        var dur = TimeSpan.FromMilliseconds(220);
        RootGrid.BeginAnimation(OpacityProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(160)));
        PillScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.0, dur) { EasingFunction = ease });
        PillScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.0, dur) { EasingFunction = ease });
        PillTranslate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0.0, dur) { EasingFunction = ease });
    }

    public void DismissSmoothly()
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
        var dur = TimeSpan.FromMilliseconds(220);

        var fade = new DoubleAnimation(0.0, dur) { EasingFunction = ease };
        fade.Completed += (_, _) =>
        {
            SpinnerRotate.BeginAnimation(RotateTransform.AngleProperty, null);
            Close();
        };

        RootGrid.BeginAnimation(OpacityProperty, fade);
        PillScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.92, dur) { EasingFunction = ease });
        PillScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.92, dur) { EasingFunction = ease });
        PillTranslate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(8.0, dur) { EasingFunction = ease });
    }
}
