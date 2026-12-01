using System.Windows;
using System.Windows.Media;

namespace Notch.Animation;

/// <summary>Attached behaviours for small spring interactions.</summary>
public static class Fx
{
    public static readonly DependencyProperty PressableProperty = DependencyProperty.RegisterAttached(
        "Pressable", typeof(bool), typeof(Fx), new PropertyMetadata(false, OnPressableChanged));

    public static bool GetPressable(DependencyObject o) => (bool)o.GetValue(PressableProperty);
    public static void SetPressable(DependencyObject o, bool value) => o.SetValue(PressableProperty, value);

    static void OnPressableChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not UIElement el || e.NewValue is not true) return;
        var scale = new ScaleTransform(1, 1);
        el.RenderTransformOrigin = new Point(0.5, 0.5);
        el.RenderTransform = scale;

        // Squish on press, bouncy release - like tapping a control on macOS/iOS.
        el.PreviewMouseLeftButtonDown += (_, _) => Animate(scale, 0.84, 0.22, 0.9);
        el.PreviewMouseLeftButtonUp += (_, _) => Animate(scale, 1.0, 0.38, 0.45);
        el.MouseLeave += (_, _) => Animate(scale, 1.0, 0.38, 0.6);
    }

    static void Animate(ScaleTransform t, double to, double response, double damping)
    {
        SpringAnimator.To(t, ScaleTransform.ScaleXProperty, to, response, damping);
        SpringAnimator.To(t, ScaleTransform.ScaleYProperty, to, response, damping);
    }
}
